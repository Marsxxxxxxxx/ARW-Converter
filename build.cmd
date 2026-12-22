@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "fx=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
set "csc=%fx%\csc.exe"
if not exist "%csc%" (
  echo Install .NET Framework 4.8 on Windows x64.
  goto fail
)
if not exist bin mkdir bin
set "common=/nologo /optimize+ /platform:x64 /codepage:65001 /warnaserror+ src\Arw.cs src\Sof3.cs src\Batch.cs src\Replacement.cs src\Version.cs"
"%csc%" /target:winexe "/out:bin\ARW Converter.exe" "/reference:%fx%\WPF\WindowsBase.dll" "/reference:%fx%\WPF\PresentationCore.dll" "/reference:%fx%\WPF\PresentationFramework.dll" /reference:System.Xaml.dll /reference:System.Windows.Forms.dll /resource:src\Main.xaml,Main.xaml %common% src\Desktop.cs || goto fail
"%csc%" /target:exe /out:bin\arw.exe %common% src\Cli.cs || goto fail
echo Built ARW Converter.exe and arw.exe in bin\
if /i "%~1"=="-Test" (
  "%csc%" /target:exe /out:bin\test.exe %common% tests\Tests.cs || goto fail
  bin\test.exe || goto fail
)
popd
exit /b 0
:fail
popd
exit /b 1
