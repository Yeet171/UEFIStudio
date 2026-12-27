@echo off
rem Builds lzma7zenc.dll (native 7-Zip 26.02 LZMA1 encoder). /MT: static CRT, no VCRedist needed.
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "%~dp0"
rem 7-Zip 26.02 sources are vendored in third-party/7z-26.02/C.
set SRC=%~dp0..\..\third-party\7z-26.02\C
cl /nologo /O2 /W3 /MT /LD /I"%SRC%" lzma7zenc.c "%SRC%\LzmaEnc.c" "%SRC%\LzFind.c" "%SRC%\LzFindMt.c" "%SRC%\LzFindOpt.c" "%SRC%\Threads.c" "%SRC%\CpuArch.c" /Fe:lzma7zenc.dll
if errorlevel 1 exit /b 1
del /q *.obj 2>nul
echo BUILD OK: lzma7zenc.dll