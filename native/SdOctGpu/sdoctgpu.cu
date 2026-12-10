// SdOctGpu - CUDA implementation of the SD-OCT B-scan reconstruction used by the SdOct programs.
// Same maths as OCTLib (OL_lin_int_fft / OL_simple_fft): background subtraction, linear-in-wavelength -> linear-in-k
// interpolation, Hann window, FFT, magnitude (dB), phase - plus depth projections for the live en-face view.
// Single precision on the GPU. Plain C API for P/Invoke.
#include <cuda_runtime.h>
#include <cufft.h>
#include <math.h>
#include <stdint.h>
#include <string.h>
#include <stdio.h>
#include <vector>
#include <algorithm>

#define EXPORT extern "C" __declspec(dllexport)

static char g_err[512] = "";
static void set_err(const char* what, int code) { snprintf(g_err, sizeof g_err, "%s (code %d)", what, code); }
#define CK(call) do { cudaError_t e_ = (call); if (e_ != cudaSuccess) { snprintf(g_err, sizeof g_err, "%s: %s", #call, cudaGetErrorString(e_)); return -1; } } while (0)

struct Ctx {
    int n = 0, h = 0, w = 0;          // raw size, A-lines, output depth bins (n/2)
    int normal = 1;                    // 1 = interpolate with spectrum, 0 = already linear in k
    uint8_t *d_frame = nullptr, *d_bg = nullptr;
    int has_bg = 0;
    int *d_li = nullptr; float *d_p = nullptr, *d_hann = nullptr;
    float *d_in = nullptr; cufftComplex *d_fft = nullptr;
    float *d_int = nullptr, *d_phase = nullptr, *d_re = nullptr, *d_im = nullptr, *d_enface = nullptr;
    cufftHandle plan = 0; bool plan_ok = false;
    cufftHandle plan_c2c = 0; bool plan_c2c_ok = false;
    cufftComplex *d_ana = nullptr, *d_ana2 = nullptr;
    float *d_shape = nullptr; int has_shape = 0;
    int win_type = 1, win_band = 0; float win_j0 = 0, win_hw = 1;     // window: 0 none, 1 Hann, 2 Hamming; band = apply inside the lit k band only
    int disp = 0; float disp_a2 = 0, disp_a3 = 0, disp_j0 = 0, disp_hw = 1;
    int db = 1;
    cudaStream_t stream = nullptr;
};

__global__ void k_prep(const uint8_t* frame, const uint8_t* bg, int has_bg, const float* shape, int has_shape, const int* li, const float* p, const float* hann,
                       float* out, int n, int h, int normal)
{
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    int j = blockIdx.y;
    if (i >= n || j >= h) return;
    const uint8_t* row = frame + (size_t)j * n;
    auto px = [&](int k) { return ((float)((int)row[k] - (has_bg ? (int)bg[k] : 0))) * (has_shape ? shape[k] : 1.f); };
    float v;
    if (normal == 2) {
        int a = li[i]; float pp = p[i];
        v = (1.f - pp) * px(a) + pp * px(a + 1);
    } else if (!normal || i == 0 || i == n - 1) {
        v = px(i);
    } else {
        int a = li[i - 1]; float pp = p[i - 1];
        v = (1.f - pp) * px(a) + pp * px(a + 1);
    }
    out[(size_t)j * n + i] = hann[i] * v;
}

__global__ void k_post(const cufftComplex* f, int stride, float* inten, float* phase, float* re, float* im, int n, int h, int w, int db,
                       float thr_min, float thr_max, int thr_phase)
{
    int k = blockIdx.x * blockDim.x + threadIdx.x;
    int j = blockIdx.y;
    if (k >= w || j >= h) return;
    cufftComplex c = f[(size_t)j * stride + k];
    float mag = (k == 0) ? fabsf(c.x) : sqrtf(c.x * c.x + c.y * c.y);
    float val = db ? 20.f * log10f(fmaxf(mag, 1e-6f)) : mag;   // floor: dark frames give -120 dB instead of -inf
    float ph = (k == 0) ? 0.f : atan2f(c.y, c.x);
    if (thr_phase && (val > thr_max || val < thr_min)) ph = 0.f;
    size_t o = (size_t)j * w + k;
    if (inten) inten[o] = val;
    if (phase) phase[o] = ph;
    if (re) re[o] = c.x;
    if (im) im[o] = (k == 0) ? 0.f : c.y;
}

// analytic signal in the k domain: keep bins 0..n/2 of the real-FFT, negative frequencies zero
__global__ void k_analytic(const cufftComplex* f, cufftComplex* ana, int n, int h)
{
    int k = blockIdx.x * blockDim.x + threadIdx.x;
    int j = blockIdx.y;
    if (k >= n || j >= h) return;
    cufftComplex v; v.x = 0.f; v.y = 0.f;
    if (k <= n / 2) v = f[(size_t)j * (n / 2 + 1) + k];
    ana[(size_t)j * n + k] = v;
}

// numerical dispersion compensation: multiply the analytic k-domain signal by exp(-i (a2 x^2 + a3 x^3)), x = (j - j0) / hw
__global__ void k_disp(cufftComplex* z, int n, int h, float a2, float a3, float j0, float hw)
{
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    int j = blockIdx.y;
    if (i >= n || j >= h) return;
    float x = fminf(fmaxf(((float)i - j0) / hw, -1.f), 1.f);       // constant phase outside the lit band: the unlit samples (camera offset) must not be chirped into depth
    float psi = a2 * x * x + a3 * x * x * x;
    float sn, cs;
    sincosf(-psi, &sn, &cs);
    cufftComplex v = z[(size_t)j * n + i];
    cufftComplex o;
    o.x = (v.x * cs - v.y * sn) / (float)n;      // cuFFT's inverse is not normalised
    o.y = (v.x * sn + v.y * cs) / (float)n;
    z[(size_t)j * n + i] = o;
}

// one block per A-line: mode 1 mean, 2 max over [d0,d1), 3 value at d0
__global__ void k_enface(const float* inten, float* out, int w, int d0, int d1, int mode)
{
    int j = blockIdx.x;
    const float* row = inten + (size_t)j * w;
    if (mode == 3) { if (threadIdx.x == 0) out[j] = row[d0]; return; }
    __shared__ float sh[256];
    float acc = (mode == 2) ? -3.0e38f : 0.f;
    for (int d = d0 + threadIdx.x; d < d1; d += blockDim.x) acc = (mode == 2) ? fmaxf(acc, row[d]) : acc + row[d];
    sh[threadIdx.x] = acc;
    __syncthreads();
    for (int s = blockDim.x / 2; s > 0; s >>= 1) {
        if (threadIdx.x < s) sh[threadIdx.x] = (mode == 2) ? fmaxf(sh[threadIdx.x], sh[threadIdx.x + s]) : sh[threadIdx.x] + sh[threadIdx.x + s];
        __syncthreads();
    }
    if (threadIdx.x == 0) out[j] = (mode == 2) ? sh[0] : sh[0] / (float)max(d1 - d0, 1);
}

EXPORT int sdgpu_device_info(char* name, int len, uint64_t* total_mem, int* major, int* minor)
{
    int n = 0;
    if (cudaGetDeviceCount(&n) != cudaSuccess || n == 0) { snprintf(g_err, sizeof g_err, "no CUDA device"); return -1; }
    cudaDeviceProp pr;
    if (cudaGetDeviceProperties(&pr, 0) != cudaSuccess) return -1;
    if (name && len > 0) { strncpy(name, pr.name, len - 1); name[len - 1] = 0; }
    if (total_mem) *total_mem = pr.totalGlobalMem;
    if (major) *major = pr.major;
    if (minor) *minor = pr.minor;
    return 0;
}

EXPORT const char* sdgpu_last_error() { return g_err; }

EXPORT void sdgpu_destroy(void* hp)
{
    Ctx* c = (Ctx*)hp;
    if (!c) return;
    if (c->plan_ok) cufftDestroy(c->plan);
    if (c->plan_c2c_ok) cufftDestroy(c->plan_c2c);
    cudaFree(c->d_ana); cudaFree(c->d_ana2); cudaFree(c->d_shape);
    cudaFree(c->d_frame); cudaFree(c->d_bg); cudaFree(c->d_li); cudaFree(c->d_p); cudaFree(c->d_hann);
    cudaFree(c->d_in); cudaFree(c->d_fft); cudaFree(c->d_int); cudaFree(c->d_phase); cudaFree(c->d_re); cudaFree(c->d_im);
    cudaFree(c->d_enface);
    if (c->stream) cudaStreamDestroy(c->stream);
    delete c;
}

EXPORT void* sdgpu_create(int raw_size, int alines)
{
    if (raw_size < 8 || alines < 1) { snprintf(g_err, sizeof g_err, "invalid size"); return nullptr; }
    Ctx* c = new Ctx();
    c->n = raw_size; c->h = alines; c->w = raw_size / 2;
    size_t N = (size_t)raw_size * alines, W = (size_t)c->w * alines;
    bool ok = cudaStreamCreate(&c->stream) == cudaSuccess &&
        cudaMalloc(&c->d_frame, N) == cudaSuccess && cudaMalloc(&c->d_bg, raw_size) == cudaSuccess &&
        cudaMalloc(&c->d_li, sizeof(int) * raw_size) == cudaSuccess && cudaMalloc(&c->d_p, sizeof(float) * raw_size) == cudaSuccess &&
        cudaMalloc(&c->d_hann, sizeof(float) * raw_size) == cudaSuccess && cudaMalloc(&c->d_in, sizeof(float) * N) == cudaSuccess &&
        cudaMalloc(&c->d_fft, sizeof(cufftComplex) * (size_t)(raw_size / 2 + 1) * alines) == cudaSuccess &&
        cudaMalloc(&c->d_int, sizeof(float) * W) == cudaSuccess && cudaMalloc(&c->d_phase, sizeof(float) * W) == cudaSuccess &&
        cudaMalloc(&c->d_re, sizeof(float) * W) == cudaSuccess && cudaMalloc(&c->d_im, sizeof(float) * W) == cudaSuccess &&
        cudaMalloc(&c->d_enface, sizeof(float) * alines) == cudaSuccess && cudaMalloc(&c->d_shape, sizeof(float) * raw_size) == cudaSuccess;
    if (!ok) { snprintf(g_err, sizeof g_err, "CUDA allocation failed: %s", cudaGetErrorString(cudaGetLastError())); sdgpu_destroy(c); return nullptr; }
    int nn = raw_size;
    if (cufftPlanMany(&c->plan, 1, &nn, nullptr, 1, raw_size, nullptr, 1, raw_size / 2 + 1, CUFFT_R2C, alines) != CUFFT_SUCCESS) {
        snprintf(g_err, sizeof g_err, "cufftPlanMany failed"); sdgpu_destroy(c); return nullptr;
    }
    c->plan_ok = true;
    cufftSetStream(c->plan, c->stream);
    if (cudaMalloc(&c->d_ana, sizeof(cufftComplex) * N) != cudaSuccess || cudaMalloc(&c->d_ana2, sizeof(cufftComplex) * N) != cudaSuccess ||
        cufftPlanMany(&c->plan_c2c, 1, &nn, nullptr, 1, raw_size, nullptr, 1, raw_size, CUFFT_C2C, alines) != CUFFT_SUCCESS) {
        snprintf(g_err, sizeof g_err, "dispersion buffers / plan failed"); sdgpu_destroy(c); return nullptr;
    }
    c->plan_c2c_ok = true;
    cufftSetStream(c->plan_c2c, c->stream);
    return c;
}

static const double kTwoPi = 6.28318530717958623;
static void build_window(const Ctx* c, std::vector<float>& hw)
{
    int n = c->n;
    hw.assign(n, 1.f);
    for (int j = 0; j < n; j++) {
        double w = 1.0;
        if (c->win_band) {
            double x = (j - c->win_j0) / c->win_hw;
            if (fabs(x) > 1.0) w = 0.0;
            else if (c->win_type == 1) w = 0.5 * (1 + cos(3.14159265358979 * x));
            else if (c->win_type == 2) w = 0.54 + 0.46 * cos(3.14159265358979 * x);
        } else {
            if (c->win_type == 1) w = 0.5 * (1 - cos(kTwoPi * j / n));
            else if (c->win_type == 2) w = 0.54 - 0.46 * cos(kTwoPi * j / n);
            if (c->win_type == 1 && c->normal == 1 && (j == 0 || j == n - 1)) w = 0.0;        // OCTLib lin_int_fft: Hann ends are zero
        }
        hw[j] = (float)w;
    }
}

// spectrum: wavelengths (nm, strictly ascending, length n) -> "Normal" system; NULL -> data already linear in k ("Linear K")
EXPORT int sdgpu_set_calibration(void* hp, const double* spectrum, int hann, int decibel)
{
    Ctx* c = (Ctx*)hp;
    int n = c->n;
    std::vector<float> hw(n);
    std::vector<int> li; std::vector<float> pp;
    c->db = decibel;
    c->win_type = hann;                     // 0 none, 1 Hann, 2 Hamming (callers that pass the old 0 / 1 flag keep working)
    if (spectrum) {
        c->normal = 1;
        li.resize(n - 2); pp.resize(n - 2);
        double start_k = 1.0 / spectrum[0];
        double step = (start_k - 1.0 / spectrum[n - 1]) / (n - 1);
        for (int z = 1; z < n - 1; z++) {
            double nl = 1.0 / (start_k - step * z);
            const double* ub = std::lower_bound(spectrum, spectrum + n, nl);      // first element >= nl (OCTLib find_index)
            int idx = (int)(ub - spectrum) - 1;
            idx = std::max(0, std::min(idx, n - 2));
            li[z - 1] = idx;
            double den = spectrum[idx + 1] - spectrum[idx];
            pp[z - 1] = den != 0 ? (float)((nl - spectrum[idx]) / den) : 0.f;
        }
        CK(cudaMemcpy(c->d_li, li.data(), sizeof(int) * (n - 2), cudaMemcpyHostToDevice));
        CK(cudaMemcpy(c->d_p, pp.data(), sizeof(float) * (n - 2), cudaMemcpyHostToDevice));
    } else {
        c->normal = 0;
    }
    build_window(c, hw);
    CK(cudaMemcpy(c->d_hann, hw.data(), sizeof(float) * n, cudaMemcpyHostToDevice));
    return 0;
}

// Vendor k-linearisation table (e.g. WPOCT "calibration_*.txt"): output sample j is taken at the fractional pixel position
// pixel_pos[j] (linear interpolation); the window is the one of OL_simple_fft (0.5 (1 - cos(2 pi j / n))).
EXPORT int sdgpu_set_pixel_map(void* hp, const double* pixel_pos, int hann, int decibel)
{
    Ctx* c = (Ctx*)hp;
    int n = c->n;
    std::vector<int> li(n); std::vector<float> pp(n); std::vector<float> hw(n);
    c->db = decibel;
    c->normal = 2;
    c->win_type = hann;
    for (int j = 0; j < n; j++) {
        double pos = pixel_pos[j];
        if (pos < 0) pos = 0;
        if (pos > n - 1) pos = n - 1;
        int a = (int)floor(pos);
        if (a > n - 2) a = n - 2;
        li[j] = a;
        pp[j] = (float)(pos - a);
    }
    build_window(c, hw);
    CK(cudaMemcpy(c->d_li, li.data(), sizeof(int) * n, cudaMemcpyHostToDevice));
    CK(cudaMemcpy(c->d_p, pp.data(), sizeof(float) * n, cudaMemcpyHostToDevice));
    CK(cudaMemcpy(c->d_hann, hw.data(), sizeof(float) * n, cudaMemcpyHostToDevice));
    return 0;
}

// Window over the k-linear samples: type 0 none, 1 Hann, 2 Hamming. band_only = 1 applies it inside the lit band
// (|j - center| <= half_width) and zeroes everything outside (also removes the noise of the unlit pixels); 0 = whole line.
EXPORT int sdgpu_set_window(void* hp, int type, int band_only, float center, float half_width)
{
    Ctx* c = (Ctx*)hp;
    c->win_type = type; c->win_band = band_only; c->win_j0 = center; c->win_hw = half_width > 1.f ? half_width : 1.f;
    std::vector<float> hw;
    build_window(c, hw);
    CK(cudaMemcpy(c->d_hann, hw.data(), sizeof(float) * c->n, cudaMemcpyHostToDevice));
    return 0;
}

// Spectral shaping: weight per camera pixel applied to the (background subtracted) fringe before the interpolation; NULL = off.
EXPORT int sdgpu_set_shaping(void* hp, const float* weights)
{
    Ctx* c = (Ctx*)hp;
    if (!weights) { c->has_shape = 0; return 0; }
    CK(cudaMemcpy(c->d_shape, weights, sizeof(float) * c->n, cudaMemcpyHostToDevice));
    c->has_shape = 1;
    return 0;
}

// Numerical dispersion compensation (centre / half width in k-linear samples; phase a2 x^2 + a3 x^3, x = (j - centre) / half_width).
EXPORT int sdgpu_set_dispersion(void* hp, int enabled, float a2, float a3, float center, float half_width)
{
    Ctx* c = (Ctx*)hp;
    c->disp = enabled; c->disp_a2 = a2; c->disp_a3 = a3; c->disp_j0 = center; c->disp_hw = half_width > 1.f ? half_width : 1.f;
    return 0;
}

EXPORT int sdgpu_set_background(void* hp, const uint8_t* bg)
{
    Ctx* c = (Ctx*)hp;
    if (!bg) { c->has_bg = 0; return 0; }
    CK(cudaMemcpy(c->d_bg, bg, c->n, cudaMemcpyHostToDevice));
    c->has_bg = 1;
    return 0;
}

// Reconstruct one B-scan. Any output pointer may be NULL. enface_mode: 0 none, 1 mean, 2 max over [d0,d1), 3 slice d0.
EXPORT int sdgpu_process(void* hp, const uint8_t* frame, float* intensity, float* phase, float* re, float* im,
                         int enface_mode, int d0, int d1, float* enface_out, float thr_min, float thr_max, int thr_phase)
{
    Ctx* c = (Ctx*)hp;
    int n = c->n, h = c->h, w = c->w;
    size_t W = (size_t)w * h;
    CK(cudaMemcpyAsync(c->d_frame, frame, (size_t)n * h, cudaMemcpyHostToDevice, c->stream));
    dim3 b1(256), g1((n + 255) / 256, h);
    k_prep<<<g1, b1, 0, c->stream>>>(c->d_frame, c->d_bg, c->has_bg, c->d_shape, c->has_shape, c->d_li, c->d_p, c->d_hann, c->d_in, n, h, c->normal);
    if (cufftExecR2C(c->plan, c->d_in, c->d_fft) != CUFFT_SUCCESS) { set_err("cufftExecR2C", 0); return -2; }
    dim3 g2((w + 255) / 256, h);
    const cufftComplex* src = c->d_fft; int stride = n / 2 + 1;
    if (c->disp) {
        k_analytic<<<g1, b1, 0, c->stream>>>(c->d_fft, c->d_ana, n, h);
        if (cufftExecC2C(c->plan_c2c, c->d_ana, c->d_ana2, CUFFT_INVERSE) != CUFFT_SUCCESS) { set_err("cufftExecC2C inverse", 0); return -2; }
        k_disp<<<g1, b1, 0, c->stream>>>(c->d_ana2, n, h, c->disp_a2, c->disp_a3, c->disp_j0, c->disp_hw);
        if (cufftExecC2C(c->plan_c2c, c->d_ana2, c->d_ana, CUFFT_FORWARD) != CUFFT_SUCCESS) { set_err("cufftExecC2C forward", 0); return -2; }
        src = c->d_ana; stride = n;
    }
    k_post<<<g2, b1, 0, c->stream>>>(src, stride, c->d_int, c->d_phase, c->d_re, c->d_im, n, h, w, c->db, thr_min, thr_max, thr_phase);
    if (enface_mode > 0 && enface_out) {
        d0 = std::max(0, std::min(d0, w - 1)); d1 = std::max(d0 + 1, std::min(d1, w));
        k_enface<<<h, 256, 0, c->stream>>>(c->d_int, c->d_enface, w, d0, d1, enface_mode);
        CK(cudaMemcpyAsync(enface_out, c->d_enface, sizeof(float) * h, cudaMemcpyDeviceToHost, c->stream));
    }
    if (intensity) CK(cudaMemcpyAsync(intensity, c->d_int, sizeof(float) * W, cudaMemcpyDeviceToHost, c->stream));
    if (phase)     CK(cudaMemcpyAsync(phase, c->d_phase, sizeof(float) * W, cudaMemcpyDeviceToHost, c->stream));
    if (re)        CK(cudaMemcpyAsync(re, c->d_re, sizeof(float) * W, cudaMemcpyDeviceToHost, c->stream));
    if (im)        CK(cudaMemcpyAsync(im, c->d_im, sizeof(float) * W, cudaMemcpyDeviceToHost, c->stream));
    CK(cudaStreamSynchronize(c->stream));
    CK(cudaGetLastError());
    return 0;
}
