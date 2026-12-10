# SdOct — Capabilities

## 1. Acquisition & Hardware Control
* **Scan Modes & Hardware Sync**: Supports 2D OCT, 3D OCT, and 3D OCE scanning modes with NI-DAQmx galvo waveform generation and counter triggering (`Dev1/ao0:1`, `Dev1/ctr0`), paired with NI-IMAQ Octoplus camera acquisition (`img0`) and serial configuration (`sync`, `tper`, `tint`, `mode`, `binn`).
* **On-the-Fly Adjustments**: Supports live exposure changes and scan setting updates while acquisition and live en-face rendering are running.
* **Simulated Hardware Mode**: Runs without a physical camera or DAQ by enabling **Simulated hardware** in the UI or passing `--simulate`.
* **Background & Data Saving**: Captures and subtracts median per-pixel backgrounds, saves raw U8 frames/volumes (`frameNNNNNNN.SDOCT.dat`), and exports en-face maps (`enface.u8`, `enface_intensity.u8`, `enface_phase.f64`).

---

## 2. CUDA GPU Reconstruction & Live En-Face
* **GPU B-Scan Reconstruction**: Performs background subtraction, linear-k interpolation, windowing, cuFFT, dB conversion, and phase extraction on the GPU (`sdoctgpu.dll` / CUDA 12.8+), reconstructing a `1000 × 2048` B-scan in **0.5 ms** (**1.3 ms** including full download) on an RTX 5070 vs. **17 ms** on CPU (`3e-5` dB mean difference). Automatically falls back to the CPU path if no CUDA GPU is available.
* **Zero-Drop Live En-Face**: In 3D OCT mode, every acquired B-scan is projected along depth (mean dB, max/MIP, or chosen depth slice) and rendered volume continuously after volume. In 3D OCE mode, displays lateral X/Y step mean projections. Rows are indexed by IMAQ buffer number so dropped display frames never shift the image (verified at 0 dropped B-scans across multi-volume runs).
* **High-Throughput Live Display**: Sustains ~42 B-scans/s display rate on the GPU path vs. ~29 B-scans/s on CPU (at ~45/s camera trigger rate).

---

## 3. Imaging & Analysis Modes
* **Processing Modes**: Supports structural intensity, phase, phase difference, Doppler, simple Doppler, speckle variance, contrast, and phase-correction pipelines.
* **Interactive Diagnostics**: Clicking the intensity B-scan positions cursors that drive live **Intensity A-scan**, **RAW A-line**, **Intensity profile**, **PHASE A-scan**, **PHASE profile** (with optional depth-level subtraction, phase unwrapping, zero-out index, and standard deviation), **Profile diff.**, and **Profile FFT** views.
* **Volume En-Face Views**: Computes 3D OCT mean depth-limited en-face images and 3D OCE peak surface intensity / minimum unwrapped phase maps between A-line cursors during volume saving.

---

## 4. Spectrometer Calibration
* **Flexible Calibration Inputs**: Loads `.spectrum` files, vendor **k-linear pixel maps** (`.txt`, supported on both GPU and CPU), or vendor **wavelength polynomials** (`.docx` calibration reports or `.txt` `C0..C3` coefficients).
* **Preconfigured Unit (`C-02233`)**: Configured for spectrometer `C-02233` (446–756 nm full range; lit pixels `1153–1611` spanning ~623.6–693.1 nm, FWHM 66.6 nm around 639.5 nm, 0.546 µm/bin in air, ~0.7 mm depth range in air).
* **Conversion Utility (`SpecConvert`)**: Converts vendor wavelength polynomial `.docx` reports into 2048-line `.spectrum` files.

---

## 5. GPU Dispersion Compensation & Resolution Tools
* **Numerical Dispersion Compensation**: Converts windowed k-linear fringes to the analytic signal and applies quadratic/cubic phase `exp(-i (a2 x² + a3 x³))` clamped to the lit k band. Supports manual `a2`/`a3` values, **Auto** optimization (~0.2 s over ~280 GPU trials), and **depth-gated** layer estimation (`DispersionEstimator.EstimateGated`).
* **Windowing & Spectral Shaping**: Provides selectable GPU windowing (`None`, `Hann`, `Hamming`) applied over either the whole line or the lit band only, plus **spectral shaping** (`(Smax / S)^strength`, weights capped at 8). On a mirror target, **Window: None + Spectral Shaping: 1.0** achieves **3.38 µm** `-6 dB` axial resolution (close to the 2.9 µm Gaussian limit).

---

## 6. Companion Utilities
* **`SpectrumViewer`**: Displays live raw fringes for two A-lines (supports `--simulate`).
* **`SpectrumAnalyzer`**: Performs mirror-based spectrometer calibration with automatic lit-pixel range detection, pinned polynomial curvature fitting, Hilbert phase / linear-k / FFT diagnostics, and `.spectrum` file export (supports `--simulate`).
