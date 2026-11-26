@echo off
rem Compila o BateriaBarra.exe com o compilador C# que já vem no Windows (.NET Framework 4.x).
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /out:"%~dp0BateriaBarra.exe" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /r:"%FW%\WPF\UIAutomationClient.dll" /r:"%FW%\WPF\UIAutomationTypes.dll" /r:"%FW%\WPF\WindowsBase.dll" ^
  "%~dp0BateriaBarra.cs"
