# SdOct – C# port of the Octoplus SD-OCT LabVIEW program

Source: `C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES\new SDOCT codes [Octoplus] (2021)`
(`RealTime_SDOCT_IMAQ_U8_State_Space_Octoplus_v3.vi` and its sub-VIs, read through the labview-mcp server).

```
SdOct.sln
src/SdOct.Core   class library (net9.0, x64)  – processing, scan planning, hardware, session
src/SdOct.App    WPF application (SdOct.exe) - the OCT program
src/SdOct.SpectrumViewer    WPF helper app (SpectrumViewer.exe) - port of Spectrum_Viewer_U8[OctoPlus].vi
src/SdOct.SpectrumAnalyzer  WPF helper app (SpectrumAnalyzer.exe) - port of Spectrum_Analyzer_U8[OctoPlus].vi
src/SdOct.UI     shared WPF plot control
tests/SdOct.Tests  xUnit tests (engine, galvo waveforms vs LabVIEW, simulated session)
```

Build / run / test:

```
dotnet build SdOct.sln -c Release
src\SdOct.App\bin\Release\net9.0-windows\SdOct.exe
dotnet test tests/SdOct.Tests
```

Tick **Simulated hardware** in the app to run without the camera and DAQ.

## VI → C# mapping

| LabVIEW | C# |
|---|---|
| `OL_Engine_Austin_I16.vi`, `OL_Engine_simple_linear_k_I16.vi` | `Oct/OctEngine.cs` (calls `OCTLib_64.dll` through `Oct/OctLib.cs`, same DLL and argument order as the Call Library Function nodes) |
| `OL_lin_int_fft`, `OL_simple_fft`, `OL_phase_calibration`, `OL_simple_threshold2`, `OL_*_Doppler*`, `OL_variance/contrast_map_filtered` | `OctLib.cs` P/Invokes (prototypes from OCTLab's own `OCTLib.h` / `*.cpp` in LabVIEW `user.lib\code`) |
| `Waveform Generation 2D OCT Angles / v3 / OCE / 3D SW.vi` | `Scan/GalvoWaveforms.cs` (2D and 3D OCT verified sample-for-sample against LabVIEW; see tests) |
| `Galvo_Init.vi` (timing, mode selection, DAQmx AO + counter) | `Scan/ScanSettings.cs` (`ScanPlanner`) + `Hardware/NiGalvoDriver.cs` (NI-DAQmx C API) |
| `IMAQ_init_Octoplus_camera.vi`, `IMAQ Extract Buffer`, `IMAQ ImageToArray` | `Hardware/OctoplusCamera.cs` (NI-IMAQ C API `imaq.dll`, serial commands `w/r sync, tper, tint, mode, binn`) |
| Main VI: acquisition loop + queue + processing loop, events, save | `Acquisition/OctSession.cs` |
| Background capture (median per pixel) / subtraction | `Processing/Tools.cs` (`BackgroundTools`) |
| Speckle / phase colour tables (formula loops) | `Processing/Palettes.cs` |
| Phase unwrap, std. dev., linear fit | `Processing/Tools.cs` (`PhaseTools`) |
| Front panel | `src/SdOct.App/MainWindow.xaml(.cs)` |

## GPU (CUDA) reconstruction and live en-face
`native/SdOctGpu/sdoctgpu.cu` (build with `native\SdOctGpu\build.bat`; needs Visual Studio 2022 and CUDA 12.8+, compiled for RTX 50xx `sm_120`, older cards and PTX)
reimplements OCTLib's B-scan reconstruction on the GPU (background subtraction, linear-k interpolation with the `.spectrum`, Hann window, cuFFT, dB, phase)
and adds depth projections. `sdoctgpu.dll` is copied next to the programs; `cufft64_11.dll` is loaded from the installed CUDA toolkit (`CUDA_PATH` or
`C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v*\bin`). Without a CUDA GPU everything falls back to the OCTLib CPU path.
* Checked against OCTLib on the same data: mean |difference| 3e-5 dB (max 0.04 dB). RTX 5070: 0.5 ms per 1000 x 2048 B-scan (1.3 ms including the full B-scan download); OCTLib on the CPU: 17 ms.
* **Live en-face (GPU)** tab of the OCT program: in 3D OCT mode every acquired B-scan (none is dropped) is projected along depth (mean dB, max (MIP) or depth slice between the chosen
  depth bins) and becomes one image row; rows = B-scans per volume (slow axis), columns = A-lines. The image fills in while the volume is scanned and keeps refreshing volume after
  volume (red line = newest row). In 3D OCE mode each B-scan is one lateral position (X step / Y step image of the mean projection). The row of a frame comes from the IMAQ buffer number,
  so dropped display frames cannot shift the image; changing the exposure therefore restarts galvo and camera together while live en-face is on.
* "GPU for B-scan display" uses the same code for the normal B-scan tabs (intensity, phase thresholded by the intensity limits) whenever no Doppler/variance/contrast processing or
  phase correction is selected; otherwise OCTLib runs as before.
* Measured on the instrument (light off, so zero data): 318 frames acquired in 7 s at 100 B-scans per volume, all processed, 0 dropped, 1.06 ms per B-scan, 3 volumes.

## Vendor spectrometer calibration
The OCT program (System box, **Vendor calibration**) can use the spectrometer vendor's calibration instead of a `.spectrum` file; "x" switches back. Restart (Stop / Start) to apply.
* **k-linear pixel map** (`.txt`, e.g. WPOCT `calibration_C-00403_111317.txt`): 2048 fractional pixel positions, one per equally spaced wavenumber sample. The A-lines are resampled at these
  positions (linear interpolation), Hann-windowed, FFT'd (dB, phase) - on the GPU (`sdgpu_set_pixel_map`) or in C# (`OctEngine.ProcessMapped`, with Re/Im so Doppler, variance, contrast and phase correction still work).
* **Wavelength polynomial** (`.docx` calibration report such as `C-02233 Calibration Report.docx`, or a `.txt` with lines `C0: ...` .. `C3: ...`): lambda(nm) = C0 + C1 p + C2 p^2 + C3 p^3 gives the
  wavelength of every pixel; it is then used like a `.spectrum` file (OCTLib / GPU interpolation). Copies of both vendor files are in `calibration/vendor`.
* **Installed unit: C-02233** (confirmed by the instrument owner, 2026-10-26); the OCT program starts with its calibration report selected. The text below explains why the earlier 625-775 nm file is superseded.
* **Check before relying on it (history):** the two vendor files belong to *different units* (C-00403 map, C-02233 report) and disagree by up to 107 pixels. For C-02233 the polynomial gives pixel 1153 = 623.6 nm and
  pixel 1611 = 693.1 nm, i.e. the lit pixels span ~70 nm, not the 625-775 nm assumed for `calibration/SDoct625-775_mirror_stepwise.spectrum` (775 nm is beyond this unit's 446-756 nm range).
  Sharpness cannot tell the two apart (the depth scale changes by ~1.9x); a mirror at a known distance can. On saved frames of the flat surface of the USAF target: own stepwise file 4 bins wide, vendor polynomial
  and map 22 bins wide - in micrometres these agree (about 12 µm) once the vendor depth scale (0.55 µm per bin) is used.

* **Live test with the mirror (light on):** polynomial C-02233: mirror peak -6 dB width 7.8 bins x 0.546 um = 4.2 um in air (surface at ~96 um); pixel map C-00403 (wrong unit): 17.5 bins wide;
  the own 625-775 nm file: 3 bins x 3.1 um = 9 um (Hann applied across the lit pixels only, coarse bins) and a depth scale that was ~1.9x too small. Envelope of the lit spectrum
  (C-02233 wavelengths): peak 639.5 nm, FWHM 66.6 nm (625-692 nm) -> Gaussian limit 2.9 um in air (2.1 um in tissue); the measured 4.2 um includes the window.
  Depth range with the vendor scale: lit pixels sample 0.15 nm per pixel -> z_max = lambda0^2/(4 dlambda) about 0.7 mm in air. The mean fringe signal reached 235 of 255 grey levels at 10 kHz / 99 us: close to saturation.

### Vendor polynomial -> LabVIEW `.spectrum` file
`tools/SpecConvert`: `SpecConvert "calibration/vendor/C-02233 Calibration Report.docx" calibration/SDoct_C-02233_vendor.spectrum` writes the per-pixel wavelengths (446.121 .. 756.030 nm, 2048 lines, 6 decimals, CRLF, 24576 bytes -
byte layout identical to `20211028_regular_spectrum_150.spectrum`). Only a wavelength polynomial can be converted; a k-linear pixel map (C-00403) has no wavelengths. Reading it back through OCTLib gives
exactly the same image as the .docx. Use it in this program by clearing the vendor box and pointing Spectrum at the file, or in the LabVIEW program through its spectrum file path.

## Numerical dispersion compensation (GPU)
**Dispersion compensation** group of the OCT program: checkbox, a2 / a3 boxes and the **Dispersion comp. (auto)** button. The GPU turns the windowed k-linear fringe into the analytic
signal (cuFFT: real FFT, keep the positive frequencies, inverse C2C FFT), multiplies it by exp(-i (a2 x^2 + a3 x^3)), x = (sample - centre) / half width over the lit part of the k range, and
transforms back (`sdgpu_set_dispersion`); with zero phase the result is identical to the plain reconstruction (0.006 dB). **Auto** searches a2 (+-60 rad) and a3 (+-30 rad) on 64 A-lines of the newest frame
(coarse grid, two refinements, ~280 GPU trials, 0.2 s) for the sharpest A-scan (sum I^2 / (sum I)^2, like the dispersion estimator of OCTproZ), then switches the compensation on. Use a mirror or another
thin strong reflector. It applies to the live B-scan, the live en-face and the en-face built while saving; with Doppler, variance, contrast or phase correction the OCTLib CPU path is used (no compensation).
* Verified on synthetic data (a2 = 30 rad recovered as 28.7, peak width 58 -> 8 bins) and on the instrument: with the C-02233 vendor calibration and the mirror the estimate is a2 = 0, a3 = 2, sharpness x1.05, width
  9.4 -> 9.6 bins - **this system's two arms are already dispersion balanced, there is nothing to gain at this depth**. The remaining 5.1 um (-6 dB) against the 2.9 um Gaussian limit comes from the spectrum shape
  and the window; the compensation matters when glass/water/tissue dispersion is added to one arm.

## Window and spectral shaping (GPU)
**Processing > Window** (None / Hann / Hamming) replaces the old Hanning checkbox (`OctSettings.Window`; `Hanning` is kept as a computed property). Hamming and the options below need the GPU path; the OCTLib CPU path
knows only Hann. **Resolution tools (GPU)** group: *Window over lit band only* (window across the lit k range found by **Detect lit band**, zero outside; `sdgpu_set_window`) and *Spectral shaping*
(each camera pixel is weighted by (Smax/S)^strength, S = smoothed source spectrum from the stored background or the mean of the frame, weights capped at 8, mean 1; `sdgpu_set_shaping`, **Update shaping** re-reads the spectrum).

Mirror peak, vendor C-02233 calibration, 10 kHz, `HwSmoke window` (sub-bin -6 dB width, 0.546 um per bin in air):

| Window | Band | Shaping | -6 dB width | Side lobes | Peak above floor |
|---|---|---|---|---|---|
| None | whole line | off | 4.08 um | -13.9 dB | 51.6 dB |
| Hann | whole line | off | 4.59 um | -11.9 dB | 49.2 dB |
| Hamming | whole line | off | 4.46 um | -12.2 dB | 49.9 dB |
| Hann | lit band | off | 6.12 um | -8.8 dB | 51.9 dB |
| Hamming | lit band | off | 5.74 um | -10.0 dB | 52.0 dB |
| None | lit band | 0.5 | 3.67 um | -12.9 dB | 50.7 dB |
| **None** | lit band | **1.0** | **3.38 um** | -10.4 dB | 47.9 dB |
| None | lit band | 1.5 | 3.41 um | -8.3 dB | 48.1 dB |
| Hamming | lit band | 1.0 | 5.25 um | -11.0 dB | 53.7 dB |

Findings: the whole-line Hann window is nearly flat across the lit pixels (they sit in the upper part of the line), so it barely apodises; a window over the lit band only costs resolution (6.1 um) in return for side lobes
that are not better than -10 dB because the real spectrum is not a clean Gaussian. **Shaping at strength 1.0 with no window gives the narrowest peak, 3.4 um (4.1 um without), close to the 2.9 um limit**, at
-10 dB side lobes and ~3 dB less peak above the noise floor. Strength above 1 only raises the side lobes. Choose window None + shaping 1.0 for resolution, Hamming + shaping for cleaner images.

### Dispersion estimation on a layered sample (scotch tape test, 2026-10-26)
- **Bug fixed:** the dispersion phase was also applied to the unlit k samples with x up to ~9, so a small negative a3 chirped the camera offset into depth and smeared the whole image (98-128 um peaks). The phase is now clamped to the lit band (constant outside).
  This may also have disturbed the earlier mirror dispersion tests; re-run `HwSmoke dispersion` with the mirror.
- **Depth-gated estimator** (`DispersionEstimator.EstimateGated`, "Layer depth bins" boxes in the app): the A-scan is cut to the layer's depth bins, transformed back to the analytic k signal and only that layer is used
  (metric: peak height, host-side FFT, ~0.5 s). The whole-A-scan sharpness metric is misled by a stronger reflection elsewhere (tape: it picked a2 16.7 / a3 12 and *widened* the back surface 8.2 -> 10.6 um).
- Result on the tape (vendor C-02233, front surface bin ~121, back surface bin ~258, 75 um optical = ~50 um tape): the gated estimate returns a2/a3 about 0 with +1...4 % peak height. **The tape has no measurable
  dispersion**, so there is nothing for the compensation to sharpen; layer widths (7-9 um with Hann) are set by window / bandwidth.

## Helper apps
Both apps park the galvos (3D OCT mode, amplitude 0), trigger the camera through the counter and show the newest frame; tick **Simulated hardware**
(or start the exe with `--simulate`) to run without the instrument. Close them before starting the OCT program (one app can own the camera at a time).

* **SpectrumViewer** – live raw fringe (spectrum) of two A-lines (row 1 / row 2). Defaults of the VI: 20 kHz, 100 µs.
* **SpectrumAnalyzer** – spectrometer calibration from a mirror fringe (defaults of the VI: 50 kHz, 20 µs, 720–890 nm, polynomial order 3):
  per A-line analytic signal (FFT, keep bins n/2 … n−11, inverse FFT), coherent average, unwrapped phase scaled onto wavenumber between the
  start/end wavelength, wavelength = 2π/k; polynomial fit between the two cursors (click/right-click in the "final spectrum" plot) gives the
  *full fitted* and *stepwise* spectra. Plot selectors as in the VI: RAW spectrum / Linear K fringe / averaged raw / Hilbert phases (with and
  without peak selection); final spectrum in wavelengths or wavenumbers; FFT with each spectrum, FFT without interpolation, per-A-line phase SD.
  *Fix spectrum* keeps the current calibration, **Save regular / full-fit spectrum** write sorted `%.6f` `.spectrum` files (the format the OCT program reads).
  Verified with synthetic mirror fringes of a non-linear spectrometer (fitted wavelengths within 1.5 nm RMS) and, for the acquisition path, on the real camera.
  **Mirror calibration on the instrument (625-775 nm):** only pixels ~1153-1611 (455 of 2048) receive light, so the VI's whole-line phase scaling breaks down (unwrapping fails
  at the weak edges: the phase span varied between 6 and 28 cycles from frame to frame). The analyzer therefore has **Auto-detect lit pixel range** (start/end index) and a
  *pinned model*: start/end wavelength are the first/last pixel of the range and only the curvature, wavelength = linear + u(1-u)(c1 + ...), is fitted to the fringe phase
  (every fourth A-line separately, median taken). With **polynomial order 2** (one curvature term) the result is stable: c1 = -22 +- 5 nm, 0.7 nm repeatability over frames,
  and an independent scan of c1 against the sharpness of the mirror A-scan agrees (best at -15 ... 0 nm); the spectrometer is almost linear in wavelength (5 nm peak-to-peak).
  Higher orders are not determined by 455 pixels (their A-line spread exceeds the coefficients). The resulting file for the OCT program is
  `calibration/SDoct625-775_mirror_stepwise.spectrum` (use **Save spectrum for the OCT program (stepwise)**): through the OCT pipeline the mirror peak is 84 dB with a 3.8-bin
  (-6 dB) width, against 80 dB / 5 bins with the old 720-890 nm file and 71 dB / 24 bins without k-linearisation. This assumes 625-775 nm is the span of the *lit* pixels (confirmed by the instrument owner, 2026-10-25). Calibrate at a lower camera speed (10 kHz, 99 us) - at 50 kHz the fringe is only a few grey levels high.
  The peak-selection finder is an interpretation of `Our Peaks DBL.vi`; "Fix spectrum" and the wavenumber view follow the VI's visible structure only.

## Hardware test (2026-10-24, PCIe-6363 `Dev1` + IMAQ `img0`)
`tools/HwSmoke` (`dotnet run --project tools/HwSmoke -c Release -- run amp 0.5` or `-- save`) was run on the connected instrument:
* DAQmx AO (`Dev1/ao0:1`, 50 kHz sample clock, regenerated waveform) + counter `Dev1/ctr0` trigger (45.45 Hz) armed and started without error.
* IMAQ: camera programmed over the serial port (line period 20 µs, exposure 19.3 µs, sync 0, mode 0x2810) and acquiring; B-scans arrive at ~41/s (trigger-limited) in live mode,
  27/s are processed (the rest are dropped by the flush step, as in the VI).
* Save of a 5-B-scan 3D OCT volume: 5/5 frames acquired and written (2 048 000 bytes each), live mode restarted afterwards.
* Fixed during the test: the frame-grabber trigger must be configured *before* the acquisition window/buffers, and `DAQmxGetTerminalNameWithDevPrefix` does not exist in the C API (terminal is built as `/Dev1/Ctr0InternalOutput`).
* The first run had the light source off (frames all 0..1). With the light on (USAF target as sample, 1 V galvo amplitudes) `HwSmoke full more` gives:
  raw fringe 0..22 (only ~9 % of the 8-bit range is used), surface at depth bin ~64, GPU vs OCTLib on real frames mean |diff| 7e-5 dB;
  background subtraction lowers the DC/fixed-pattern bins (3..11) from 32.9 to 28.7 dB; live en-face (100 x 1000, 4 volumes in 9 s) shows the USAF target, all 409 B-scans processed,
  0 dropped, 1.5 ms per B-scan; a saved 60-B-scan volume reproduces the live en-face from its files (differences only from the byte clipping of negative dB values);
  exposure change and "Apply scan settings" while running keep the live en-face going; Doppler, simple Doppler, variance, contrast and phase correction all run on real data;
  3D OCE live en-face (20 x 20 positions) runs; B-scan display 42 /s with the GPU path vs 29 /s on the CPU path (camera delivers ~45 /s).
* Found and fixed with the hardware: a shutdown race (buffers freed while a frame was still being copied) that crashed the program; start/stop was then stress-tested 25 times.
* Not verifiable with the target in the beam: spectrum calibration needs a mirror as sample (the analyzer gave nonsense on the target, as expected).

## Front-panel tools (ported)
* Image cursor: click the intensity image (X = A-line, Y = depth). It drives "PHASE profile" (phase at cursor depth vs A-line), "Intensity profile" (intensity at cursor depth vs A-line) and "PHASE A-scan" (phase of the cursor A-line).
* Structural tabs: INTENSITY A-scan, RAW A-line (fringe after background handling), Intensity profile.
* Phase tabs: PHASE profile (optional subtraction of the "depth level 2" profile, unwrap, zero-out index, std. dev. before unwrapping), Profile diff., Profile FFT (`LV_Phase_Profile_FFT` + `LV_FFT`: unwrap, linear-fit removal, 20·log10 real FFT, first *FFT phase offset* bins dropped), PHASE A-scan.
* En face / 3D OCE tab, filled while a volume is saved: 3D OCT = mean intensity between the depth limits per A-line (rows = B-scans); 3D OCE = per position, peak surface intensity and minimum unwrapped phase between two A-line cursors (rows = Y step, columns = X step, X fast). Saved as `enface.u8` / `enface_intensity.u8` and `enface_phase.f64`.

## Known differences / not ported
* "Phase Profile Diff." in the VI runs the unwrapped profile through an NI Express VI (`Ex_Inst_Time Domain Math`) whose setting is not visible in the export; this port shows the sample-to-sample difference.
* The "Phase difference" B-scan image compares neighbouring A-lines; the VI's two Re/Im inputs could not be traced to a source, so this is an interpretation.
* 3D OCE frame order is taken as X fast / Y slow (the waveform generator does this); the VI's loop nesting was not fully resolved.
* `Spectrum_Analyzer_U8[OctoPlus].vi`, `Spectrum_Viewer_U8[OctoPlus].vi`, `Linear_k_fringe_*` / `LinInterp.dll` utilities (separate tools of the project, not part of the main program).
* Saved files: frames are raw U8 `frameNNNNNNN.SDOCT.dat` (BScanWidth × 2048, row-major); `enface.u8` (3D OCT), `spectrum`, `imaq.cfg` (INI, not NI LVConfig) and
  `background_fringe.2048.dat` are this port's own layout – verify against your offline processing code.
* Number of IMAQ buffers is capped by the frame-grabber memory formula guessed from the VI (58 GB).
* The Doppler/variance/contrast engines are called with the argument order of the original wrapper VIs (contrast assumed identical to variance).
* OCTLib_64.dll and libfftw3-3.dll are copied from LabVIEW's `user.lib\dll64` (OCTLab: Clear BSD; FFTW: GPL).
