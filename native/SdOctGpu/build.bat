@echo off
rem Builds sdoctgpu.dll for the installed RTX card (sm_120 = Blackwell) plus older architectures and PTX.
rem Needs: Visual Studio 2022 (C++ tools) and the CUDA toolkit 12.8 or newer.
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
set CUDA=C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v12.9
"%CUDA%\bin\nvcc.exe" -O3 --shared -o "%~dp0sdoctgpu.dll" "%~dp0sdoctgpu.cu" -gencode arch=compute_120,code=sm_120 -gencode arch=compute_90,code=sm_90 -gencode arch=compute_86,code=sm_86 -gencode arch=compute_120,code=compute_120 -cudart static -L"%CUDA%\lib\x64" -lcufft
if errorlevel 1 exit /b 1
