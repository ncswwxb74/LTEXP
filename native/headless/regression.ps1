# PowerShell 7, Windows. Generates filedebug records only, with no device access.
param([string]$Executable = (Join-Path $PSScriptRoot 'out/ltexp-headless.exe'))
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-file-fixture-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$uuid = '43e87143-3aa9-4afb-884e-c546d7a7f151'
$time = '2020-01-01T00:00:00.000000000Z'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
function Assert($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Hash([byte[]]$Bytes) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant() }
function Record([int]$Partition, [int]$Block, [char]$Kind, [byte[]]$Data = @()) {
    [IO.File]::WriteAllBytes((Join-Path $fixture "${Partition}_${Block}_${Kind}"), $Data)
}
function Extent([long]$FileOffset, [int]$Block, [int]$ByteOffset, [int]$Length) {
    "<extent><fileoffset>$FileOffset</fileoffset><partition>b</partition><startblock>$Block</startblock><byteoffset>$ByteOffset</byteoffset><bytecount>$Length</bytecount></extent>"
}
$times = -join (@('creationtime','changetime','modifytime','accesstime','backuptime') | ForEach-Object { "<$_>$time</$_>" })
function FileEntry([string]$Name, [long]$Size, [int]$Uid, [string]$Extents) {
    "<file><name>$Name</name><length>$Size</length><readonly>false</readonly>$times<fileuid>$Uid</fileuid>$Extents</file>"
}
# Fixed POSIX ustar record, one member and two EOF blocks. No host timestamps.
$tar = [byte[]]::new(2048)
function TarField([int]$Offset, [string]$Text) { [Text.Encoding]::ASCII.GetBytes($Text).CopyTo($tar, $Offset) }
$member = $utf8.GetBytes("LTEXP read-only fixture`n")
TarField 0 'hello.txt'
TarField 100 "0000644`0"
TarField 108 "0000000`0"
TarField 116 "0000000`0"
TarField 124 (([Convert]::ToString($member.Length, 8)).PadLeft(11, '0') + "`0")
TarField 136 "00000000000`0"
TarField 148 '        '
TarField 156 '0'
TarField 257 "ustar`0"
TarField 263 '00'
$sum = 0
for ($i = 0; $i -lt 512; $i++) { $sum += $tar[$i] }
TarField 148 (([Convert]::ToString($sum, 8)).PadLeft(6, '0') + "`0 ")
$member.CopyTo($tar, 512)
$tarHash = 'c9d8e188ae0a6f30900a4d77badb26fd75ad6c826af69c74f3a09450ba62dedc'
Assert ((Hash $tar) -eq $tarHash) 'Canonical fixture TAR hash changed'
$ansi = ('VOL1ABC123'.PadRight(24) + 'LTFS').PadRight(80)
foreach ($partition in 0,1) {
    $id = 'ab'[$partition]
    $label = "<?xml version=`"1.0`" encoding=`"UTF-8`"?>`n<ltfslabel version=`"2.4.0`"><creator>LTEXP fixture</creator><formattime>$time</formattime><volumeuuid>$uuid</volumeuuid><location><partition>$id</partition></location><partitions><index>a</index><data>b</data></partitions><blocksize>4096</blocksize><compression>false</compression></ltfslabel>"
    Record $partition 0 R ($utf8.GetBytes($ansi))
    Record $partition 1 F
    Record $partition 2 R ($utf8.GetBytes($label))
    Record $partition 3 F
}
# Logical TAR order reverses its physical tape blocks. One starts inside a block.
Record 1 4 R ([byte[]](@(0xFF,0xFE) + $tar[700..2047]))
Record 1 5 R ([byte[]]$tar[0..699])
Record 1 6 R ($utf8.GetBytes('offset64'))
Record 1 7 F
Record 0 4 F
$tarExtents = '<extentinfo>' + (Extent 0 5 0 700) + (Extent 700 4 2 1348) + '</extentinfo>'
$large = [long]4294967396
$largeExtents = '<extentinfo>' + (Extent $large 6 0 8) + '</extentinfo>'
$files = (FileEntry 'pack.tar' $tar.Length 2 $tarExtents) + (FileEntry 'empty' 0 3 '') + (FileEntry 'large' ($large + 8) 4 $largeExtents)
$padding = "<!--" + ("x" * 262144) + "-->"
function IndexXml([char]$Id, [int]$StartBlock, [string]$BackPointer) {
    "<?xml version=`"1.0`" encoding=`"UTF-8`"?>`n<ltfsindex version=`"2.4.0`"><creator>LTEXP fixture</creator><volumeuuid>$uuid</volumeuuid><generationnumber>9</generationnumber><updatetime>$time</updatetime><location><partition>$Id</partition><startblock>$StartBlock</startblock></location>$BackPointer<allowpolicyupdate>false</allowpolicyupdate><highestfileuid>4</highestfileuid><directory><name>LTEXP fixture</name><readonly>false</readonly>$times<fileuid>1</fileuid><contents>$files</contents></directory>$padding</ltfsindex>`n"
}
$expectedXml = $utf8.GetBytes((IndexXml 'a' 5 '<previousgenerationlocation><partition>b</partition><startblock>8</startblock></previousgenerationlocation>'))
function Write-FilemarkTerminatedIndex([int]$Partition, [int]$Block, [byte[]]$XmlBytes) {
    for ($offset = 0; $offset -lt $XmlBytes.Length; $offset += 4096) {
        $end = [Math]::Min($offset + 4096, $XmlBytes.Length)
        Record $Partition $Block R ([byte[]]$XmlBytes[$offset..($end - 1)])
        $Block++
    }
    Record $Partition $Block F
    Record $Partition ($Block + 1) E
}
Write-FilemarkTerminatedIndex 0 5 $expectedXml
Write-FilemarkTerminatedIndex 1 8 ($utf8.GetBytes((IndexXml 'b' 8 '')))

function Snapshot {
    (Get-ChildItem -LiteralPath $fixture -File | Sort-Object Name | ForEach-Object {
        '{0} {1}' -f $_.Name, (Get-FileHash -LiteralPath $_.FullName).Hash
    }) -join "`n"
}
function Start-Helper {
    $info = [Diagnostics.ProcessStartInfo]::new([IO.Path]::GetFullPath($Executable))
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardInputEncoding = $utf8
    $info.CreateNoWindow = $true
    $info.Environment["PATH"] = Join-Path $env:SystemRoot "System32"
    $info.ArgumentList.Add('file')
    $info.ArgumentList.Add($fixture)
    $process = [Diagnostics.Process]::Start($info)
    @{ Process = $process; Input = $process.StandardInput; Output = $process.StandardOutput.BaseStream;
       Diagnostics = $process.StandardError.ReadToEndAsync() }
}
function Frame($Session) {
    $deadline = [Threading.CancellationTokenSource]::new(15000)
    try {
        $header = [IO.MemoryStream]::new()
        $buffer = [byte[]]::new(1)
        do {
            $task = $Session.Output.ReadAsync($buffer, 0, 1, $deadline.Token)
            try { $count = $task.WaitAsync($deadline.Token).GetAwaiter().GetResult() }
            catch { throw "Timed out or failed waiting for protocol frame: $_" }
            if (!$count) {
                $detail = if ($Session.Diagnostics.IsCompletedSuccessfully) { $Session.Diagnostics.Result } else { '' }
                throw "Unexpected protocol EOF. $detail"
            }
            if ($buffer[0] -ne 10) { $header.WriteByte($buffer[0]) }
        } while ($buffer[0] -ne 10 -and $header.Length -le 4096)
        $meta = $utf8.GetString($header.ToArray()) | ConvertFrom-Json
        Assert ($meta.bytes -ge 0 -and $meta.bytes -le 16777216) 'Invalid payload length'
        $bytes = [byte[]]::new($meta.bytes)
        $at = 0
        while ($at -lt $bytes.Length) {
            $count = $Session.Output.ReadAsync($bytes, $at, $bytes.Length - $at, $deadline.Token).WaitAsync($deadline.Token).GetAwaiter().GetResult()
            Assert ($count -gt 0) 'Unexpected EOF in payload'
            $at += $count
        }
        @{ Meta = $meta; Bytes = $bytes }
    } finally { $deadline.Dispose() }
}
function Send($Session, [string]$Command) { $Session.Input.Write("$Command`n"); $Session.Input.Flush() }
function CheckFrame($Frame, [string]$Event, [string]$Status = 'ok') {
    Assert ($Frame.Meta.event -eq $Event -and $Frame.Meta.status -eq $Status) ($Frame.Meta | ConvertTo-Json -Compress)
}
function End-Helper($Session, [int]$Code) {
    Assert ($Session.Process.WaitForExit(10000)) 'Helper did not release promptly'
    Assert ($Session.Process.ExitCode -eq $Code) "Unexpected exit code $($Session.Process.ExitCode)"
}
function Audit($Frame) {
    Assert ($Frame.Meta.blockedWrites -eq 0 -and $Frame.Meta.indexWriteAttempts -eq 0 -and $Frame.Meta.releaseErrors -eq 0) ($Frame.Meta | ConvertTo-Json -Compress)
    Assert ($Frame.Meta.locateCalls -gt 0) 'Expected actual locate callbacks'
}
function Close-TestProcess($Session) {
    if ($null -ne $Session) {
        if (!$Session.Process.HasExited) { $Session.Process.Kill(); $Session.Process.WaitForExit() }
        $Session.Process.Dispose()
    }
}

$s = $null
try {
    $before = Snapshot
    $s = Start-Helper
    $ready = Frame $s
    CheckFrame $ready 'ready'
    Assert ($ready.Meta.uuid -eq $uuid -and $ready.Meta.generation -eq 9 -and $ready.Meta.blockSize -eq 4096) 'Wrong volume identity'
    Assert ($ready.Meta.cancelEvent -ceq "Local\LTEXP.Headless.$($s.Process.Id)") 'Wrong cancellation event escaping'
    Send $s 'index'
    $xml = [IO.MemoryStream]::new()
    do {
        $frame = Frame $s
        if ($frame.Meta.event -eq 'index_chunk') { CheckFrame $frame 'index_chunk'; $xml.Write($frame.Bytes) }
    } while ($frame.Meta.event -eq 'index_chunk')
    CheckFrame $frame 'index'
    Assert ((Hash $xml.ToArray()) -eq (Hash $expectedXml)) 'Index bytes differ from tape records'

    Send $s "read`t0`t8192`t/pack.tar"
    $whole = Frame $s
    CheckFrame $whole 'read'
    Assert ($whole.Meta.eof -and (Hash $whole.Bytes) -eq $tarHash) 'Whole TAR hash or short EOF differs'
    Send $s "read`t512`t$($member.Length)`t/pack.tar"
    $selected = Frame $s
    CheckFrame $selected 'read'
    Assert ((Hash $selected.Bytes) -eq (Hash $member)) 'Member content differs'
    Send $s "read`t690`t25`t/pack.tar"
    $crossing = Frame $s
    CheckFrame $crossing 'read'
    Assert ((Hash $crossing.Bytes) -eq (Hash ([byte[]]$tar[690..714]))) 'Cross-extent read differs'
    Send $s "read`t$($large - 2)`t10`t/large"
    $largeRange = Frame $s
    CheckFrame $largeRange 'read'
    Assert ([Convert]::ToHexString($largeRange.Bytes) -eq '00006F66667365743634') 'Sparse or >4 GiB read differs'
    Send $s "read`t0`t10`t/empty"
    $empty = Frame $s
    CheckFrame $empty 'read'
    Assert ($empty.Meta.eof -and !$empty.Meta.bytes) 'Invalid empty-file response'
    Send $s "read`t9223372036854775807`t1`t/pack.tar"
    CheckFrame (Frame $s) 'read' 'bad_request'
    Send $s 'close'
    $closed = Frame $s
    CheckFrame $closed 'closed'
    Audit $closed
    Assert ($closed.Meta.readRequests -eq 6) 'Unexpected logical read count'
    End-Helper $s 0
    Close-TestProcess $s

    $s = Start-Helper
    $ready = Frame $s
    CheckFrame $ready 'ready'
    Send $s 'index'
    CheckFrame (Frame $s) 'index_chunk'
    $cancel = [Threading.EventWaitHandle]::OpenExisting($ready.Meta.cancelEvent)
    try { Assert ($cancel.Set()) 'Failed to signal cancellation' } finally { $cancel.Dispose() }
    do { $interrupted = Frame $s } while ($interrupted.Meta.event -eq 'index_chunk')
    CheckFrame $interrupted 'index' 'cancelled'
    $cancelled = Frame $s
    CheckFrame $cancelled 'closed' 'cancelled'
    Audit $cancelled
    End-Helper $s 3
    Close-TestProcess $s

    $s = Start-Helper
    CheckFrame (Frame $s) 'ready'
    $s.Input.Close()
    $reopened = Frame $s
    CheckFrame $reopened 'closed'
    Audit $reopened
    End-Helper $s 0
    Assert ((Snapshot) -ceq $before) 'Fixture records changed during helper lifecycle'
    Close-TestProcess $s
    $s = $null

    # Corrupt one label and verify startup rejects the fixture without writing it.
    Record 0 2 R ($utf8.GetBytes('not an LTFS label'))
    $damaged = Snapshot
    $s = Start-Helper
    $failed = Frame $s
    CheckFrame $failed 'open' 'ltfs_error'
    Assert ($failed.Meta.stage -eq 'read_index' -and $failed.Meta.code -lt 0) 'Expected an LTFS index open failure'
    Assert ($failed.Meta.blockedWrites -eq 0 -and $failed.Meta.indexWriteAttempts -eq 0 -and $failed.Meta.releaseErrors -eq 0) 'Failed startup had unsafe cleanup'
    End-Helper $s 1
    Assert ((Snapshot) -ceq $damaged) 'Failed startup changed fixture records'
    "PASS filedebug TAR SHA-256 $tarHash; member SHA-256 $(Hash $member)"
    "PASS native closes $($closed.Meta | ConvertTo-Json -Compress)"
    "PASS cancel $($cancelled.Meta | ConvertTo-Json -Compress), reopen, failed startup and unchanged per-record hashes"
    'SKIP physical tape acceptance (host inventory empty, fixture-only regression)'
} finally {
    Close-TestProcess $s
    if ($null -ne $s -and $s.Diagnostics.IsCompletedSuccessfully -and $s.Diagnostics.Result) { Write-Verbose $s.Diagnostics.Result }
    $resolvedFixture = (Resolve-Path -LiteralPath $fixture).Path
    $expectedParent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())
    if ((Split-Path -Parent $resolvedFixture) -ieq $expectedParent -and (Split-Path -Leaf $resolvedFixture) -like 'LTEXP-file-fixture-*') {
        Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
    }
}
