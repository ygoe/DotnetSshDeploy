@echo off
setlocal

:: ----- Build project -----

:: Initialise
pushd "%~dp0"
:: The native AOT build calls vswhere to find the C++ linker
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"

:: Clean
if exist release rd /s /q release || goto error
dotnet clean -nologo -v q -c Release || goto error

:: Build
powershell write-host -fore Blue Building dotnet tool package...
dotnet pack DotnetSshDeploy -nologo -c Release -o release || goto error

powershell write-host -fore Blue Building standalone program for win-x64...
call :publish win-x64 || goto error

:: The ARM64 linker is an optional component of Visual Studio
set "ARM64TOOLS="
for /f "usebackq delims=" %%i in (`vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 -property installationPath`) do set "ARM64TOOLS=%%i"
if defined ARM64TOOLS (
	powershell write-host -fore Blue Building standalone program for win-arm64...
	call :publish win-arm64 || goto error
) else (
	powershell write-host -fore Yellow Skipping win-arm64: C++ ARM64 build tools are not installed in Visual Studio.
)

:: ----- Finish -----

:: Restore without runtime to clear errors in Visual Studio
dotnet restore -v q || goto error

:: Exit
powershell write-host -fore Green Build finished.
popd
timeout /t 2 /nobreak >nul 2>nul
exit /b 0

:publish
dotnet publish SshDeployCli -nologo -c Release -r %1 -o release\symbols\%1 || exit /b 1
md release\%1 || exit /b 1
move release\symbols\%1\ssh-deploy.exe release\%1 >nul || exit /b 1
exit /b 0

:error
powershell write-host -fore Red Build failed.
popd
pause
exit /b 1
