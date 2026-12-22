@echo off
rem Builds lzma7zenc.dll -- native 7-Zip 26.02 LZMA1 encoder for BiosEditor.
rem Same source set + /O2 flags as diag/harness/build.bat (the proven
rem byte-identical C reference), plus /LD /MT: DLL form, static CRT so the
rem self-contained package needs no VCRedist.
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "%~dp0"
rem 7-Zip 26.02 sources are vendored in-repo (third-party/7z-26.02/C) so the
rem build is reproducible from a fresh checkout - no external diag/7zsrc-dl.
set SRC=%~dp0..\..\third-party\7z-26.02\C
cl /nologo /O2 /W3 /MT /LD /I"%SRC%" lzma7zenc.c "%SRC%\LzmaEnc.c" "%SRC%\LzFind.c" "%SRC%\LzFindMt.c" "%SRC%\LzFindOpt.c" "%SRC%\Threads.c" "%SRC%\CpuArch.c" /Fe:lzma7zenc.dll
if errorlevel 1 exit /b 1
del /q *.obj 2>nul
echo BUILD OK: lzma7zenc.dll