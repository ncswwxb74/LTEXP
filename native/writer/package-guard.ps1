function Assert-ProductionWriterRuntime([string]$Path) {
    $directory = Get-Item -LiteralPath $Path -Force
    if (!$directory.PSIsContainer) { throw 'Expected a writer runtime directory.' }
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Reparse point in writer runtime $Path"
    }
    if (($directory.FullName -split '[\\/]') -contains 'out-test') {
        throw "Writer packaging rejects the out-test runtime at $Path"
    }
    $unexpected = Get-ChildItem -LiteralPath $Path -Recurse -Force | Where-Object {
        ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $_.Name -eq 'out-test' -or
        $_.Name -in @('libdriver-file.dll', 'libdriver_generic_file.dll')
    } | Select-Object -First 1
    if ($unexpected) { throw "Unexpected writer test or linked entry $($unexpected.FullName)" }
    $exe = Join-Path $directory.FullName 'ltexp-write.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing writer executable at $exe" }
    $kind = & $exe --package-kind
    if ($LASTEXITCODE -ne 0 -or ($kind -join "`n") -cne 'LTEXP writer production') {
        throw "The writer executable at $exe did not identify itself as a production runtime."
    }
}
