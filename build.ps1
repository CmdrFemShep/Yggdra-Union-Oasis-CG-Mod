# Build the Windows x64 application using the installed .NET Framework compiler.
# All inputs and the output are beside this script. No downloads are performed.
$ErrorActionPreference = 'Stop'

$compilerCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $compiler) {
    throw 'The .NET Framework C# compiler was not found. Install .NET Framework 4.5 or later, then run this script again.'
}

$sourceNames = @(
    'AssemblyInfo.cs',
    'ArchiveCore.cs',
    'ExePatcher.cs',
    'OasisPatchEngine.cs',
    'OasisPatcherGui.cs'
)
$sources = @($sourceNames | ForEach-Object { Join-Path $PSScriptRoot $_ })
$manifest = Join-Path $PSScriptRoot 'app.manifest'
foreach ($inputFile in @($sources) + @($manifest)) {
    if (-not (Test-Path -LiteralPath $inputFile -PathType Leaf)) {
        throw ('Required build input is missing: ' + $inputFile)
    }
}

$output = Join-Path $PSScriptRoot 'Oasis-CG-Patcher-v2.2.exe'
$arguments = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    '/main:OasisPatcherProgram',
    ('/win32manifest:' + $manifest),
    ('/out:' + $output),
    '/reference:System.Windows.Forms.dll,System.Drawing.dll,System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Web.Extensions.dll'
) + $sources

& $compiler @arguments
if ($LASTEXITCODE -ne 0) {
    throw ('Compilation failed with exit code ' + $LASTEXITCODE + '.')
}
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) {
    throw 'Compilation did not produce the expected application.'
}
Write-Host ('Built ' + $output)
