# Compile PushFilter.exe avec le compilateur fourni avec Windows (aucune installation requise).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot; $src = "$root\src"; $out = "$root\dist"
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
New-Item -ItemType Directory -Force $out | Out-Null
if (-not (Test-Path "$src\on.ico")) { & "$src\make-icons.ps1" -OutDir $src }
$refs = @("$fw\WPF\PresentationFramework.dll","$fw\WPF\PresentationCore.dll","$fw\WPF\WindowsBase.dll","$fw\WPF\UIAutomationClient.dll","$fw\WPF\UIAutomationTypes.dll",
  'System.Xaml.dll','System.Windows.Forms.dll','System.Drawing.dll','System.Web.Extensions.dll',
  "$fw\System.Runtime.dll","$fw\System.Runtime.InteropServices.WindowsRuntime.dll","$fw\System.Runtime.WindowsRuntime.dll") + ('UI','Foundation','ApplicationModel','Data' | ForEach-Object { "$env:WINDIR\System32\WinMetadata\Windows.$_.winmd" }) | ForEach-Object { "/r:$_" }
$res = 'Styles.xaml','MainWindow.xaml','RuleWindow.xaml','on.ico','off.ico' | ForEach-Object { "/res:$src\$_,$_" }
& "$fw\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 "/out:$out\PushFilter.exe" "/win32icon:$src\on.ico" "/win32manifest:$src\app.manifest" $refs $res "$src\Core.cs" "$src\Watcher.cs" "$src\BrowserWatcher.cs" "$src\Ui.cs"
if ($LASTEXITCODE -ne 0) { throw 'Echec de la compilation' }
# Les tests ne sont pas dans le depot git : ils sont lances seulement s'ils sont presents.
if (Test-Path "$root\tests\CoreTests.cs") {
  & "$fw\csc.exe" /nologo /codepage:65001 "/out:$root\tests\CoreTests.exe" /r:System.Web.Extensions.dll "$src\Core.cs" "$root\tests\CoreTests.cs"
  if ($LASTEXITCODE -ne 0) { throw 'Echec de la compilation des tests' }
  & "$root\tests\CoreTests.exe"
  if ($LASTEXITCODE -ne 0) { throw 'Des tests echouent' }
}
"OK : $out\PushFilter.exe"
