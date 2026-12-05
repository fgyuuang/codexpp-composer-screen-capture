$ErrorActionPreference = 'Stop'
try {
    Add-Type -Path $env:CODEXPP_CAPTURE_SOURCE -ReferencedAssemblies System.Drawing,System.Windows.Forms,UIAutomationClient,UIAutomationTypes,WindowsBase
    $result = [CodexPlusScreenCapture]::Run($env:CODEXPP_CAPTURE_HIDE -eq '1')
    [Console]::Out.WriteLine($result)
} catch {
    [Console]::Out.WriteLine('error:helper')
}
