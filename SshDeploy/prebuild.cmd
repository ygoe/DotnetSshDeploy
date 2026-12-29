@echo off
set ProjectDir=%1
echo on

if exist "%ProjectDir%Renci.SshNet.dll.gz" del "%ProjectDir%Renci.SshNet.dll.gz"
7za a -tgzip -mx9 "%ProjectDir%Renci.SshNet.dll.gz" "%ProjectDir%..\packages\SSH.NET.*\lib\net462\Renci.SshNet.dll" >nul

if exist "%ProjectDir%Microsoft.Bcl.AsyncInterfaces.dll.gz" del "%ProjectDir%Microsoft.Bcl.AsyncInterfaces.dll.gz"
7za a -tgzip -mx9 "%ProjectDir%Microsoft.Bcl.AsyncInterfaces.dll.gz" "%ProjectDir%..\packages\Microsoft.Bcl.AsyncInterfaces.*\lib\net462\Microsoft.Bcl.AsyncInterfaces.dll" >nul
