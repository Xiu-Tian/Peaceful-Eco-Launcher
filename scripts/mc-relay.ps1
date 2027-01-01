[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('host', 'join', 'status', 'stop', 'doctor', 'probe')]
    [string]$Action = 'host',

    [string]$Invite,

    [string]$InviteFile,

    [ValidateRange(1, 65535)]
    [int]$MinecraftPort = 25565,

    [ValidateRange(1, 65535)]
    [int]$LocalPort = 25565,

    [string]$GuestIp,

    [string]$DataDirectory,

    [string]$EasyTierDirectory,

    [string]$Relay = 'tcp://easytier.weiai.org.cn:11010',

    [switch]$RelayOnly,

    [switch]$CopyInvite,

    [switch]$ForceDownload
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

if ($Action -eq 'probe') { Write-Output 'PEL_BRIDGE_SCRIPT_STARTED' }

$script:ModuleVersion = '0.2.1'
$script:EasyTierVersion = '2.6.4'
$script:EasyTierAsset = 'easytier-windows-x86_64-v2.6.4.zip'
$script:EasyTierUrl = 'https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/easytier-windows-x86_64-v2.6.4.zip'
$script:EasyTierSha256 = '27AF91E270E554709B048BD32327FEFD2DFCE5062AE1E8701AF7550C6F525F84'
$script:HostVirtualIp = '10.144.144.1'

if (-not ('MCEasyRelay.ProcessHost' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace MCEasyRelay
{
    public static class ProcessHost
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            ref SECURITY_ATTRIBUTES securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref STARTUPINFOEX startupInfo,
            out PROCESS_INFORMATION processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(
            IntPtr attributeList,
            int attributeCount,
            int flags,
            ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(
            IntPtr attributeList,
            uint flags,
            IntPtr attribute,
            IntPtr value,
            IntPtr size,
            IntPtr previousValue,
            IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint CREATE_ALWAYS = 2;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        private const uint STARTF_USESTDHANDLES = 0x00000100;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private static readonly IntPtr ProcThreadAttributeHandleList = new IntPtr(0x00020002);
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        private static IntPtr OpenInheritableFile(string path, uint access, uint disposition)
        {
            SECURITY_ATTRIBUTES attributes = new SECURITY_ATTRIBUTES();
            attributes.nLength = Marshal.SizeOf(attributes);
            attributes.bInheritHandle = 1;
            IntPtr handle = CreateFile(
                path,
                access,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                ref attributes,
                disposition,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);
            if (handle == InvalidHandleValue)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            return handle;
        }

        public static int Start(
            string executable,
            string arguments,
            string workingDirectory,
            string stdoutPath,
            string stderrPath)
        {
            IntPtr stdinHandle = IntPtr.Zero;
            IntPtr stdoutHandle = IntPtr.Zero;
            IntPtr stderrHandle = IntPtr.Zero;
            IntPtr attributeList = IntPtr.Zero;
            IntPtr handleList = IntPtr.Zero;
            try
            {
                stdinHandle = OpenInheritableFile("NUL", GENERIC_READ, OPEN_EXISTING);
                stdoutHandle = OpenInheritableFile(stdoutPath, GENERIC_WRITE, CREATE_ALWAYS);
                stderrHandle = OpenInheritableFile(stderrPath, GENERIC_WRITE, CREATE_ALWAYS);

                STARTUPINFOEX startupInfo = new STARTUPINFOEX();
                startupInfo.StartupInfo.cb = Marshal.SizeOf(startupInfo);
                startupInfo.StartupInfo.dwFlags = (int)STARTF_USESTDHANDLES;
                startupInfo.StartupInfo.hStdInput = stdinHandle;
                startupInfo.StartupInfo.hStdOutput = stdoutHandle;
                startupInfo.StartupInfo.hStdError = stderrHandle;

                IntPtr attributeListSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
                attributeList = Marshal.AllocHGlobal(attributeListSize);
                if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.WriteIntPtr(handleList, 0, stdinHandle);
                Marshal.WriteIntPtr(handleList, IntPtr.Size, stdoutHandle);
                Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, stderrHandle);
                if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributeHandleList,
                    handleList,
                    new IntPtr(IntPtr.Size * 3),
                    IntPtr.Zero,
                    IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                startupInfo.lpAttributeList = attributeList;

                StringBuilder commandLine = new StringBuilder();
                commandLine.Append('"').Append(executable.Replace("\"", "\\\"")).Append('"');
                if (!string.IsNullOrEmpty(arguments))
                {
                    commandLine.Append(' ').Append(arguments);
                }

                PROCESS_INFORMATION processInformation;
                bool started = CreateProcess(
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    true,
                    CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT,
                    IntPtr.Zero,
                    workingDirectory,
                    ref startupInfo,
                    out processInformation);
                if (!started)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                CloseHandle(processInformation.hThread);
                CloseHandle(processInformation.hProcess);
                return processInformation.dwProcessId;
            }
            finally
            {
                if (attributeList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attributeList);
                    Marshal.FreeHGlobal(attributeList);
                }
                if (handleList != IntPtr.Zero) { Marshal.FreeHGlobal(handleList); }
                if (stdinHandle != IntPtr.Zero) { CloseHandle(stdinHandle); }
                if (stdoutHandle != IntPtr.Zero) { CloseHandle(stdoutHandle); }
                if (stderrHandle != IntPtr.Zero) { CloseHandle(stderrHandle); }
            }
        }
    }
}
'@
}

function Resolve-DataDirectory {
    if ($DataDirectory) {
        $path = [IO.Path]::GetFullPath($DataDirectory)
    } else {
        $path = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MCEasyRelay'
    }

    if (-not (Test-Path -LiteralPath $path)) {
        New-Item -ItemType Directory -Path $path -Force | Out-Null
    }
    return $path
}

function Get-RandomToken {
    param([int]$ByteCount)

    $bytes = [byte[]]::new($ByteCount)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $rng.GetBytes($bytes)
    } finally {
        $rng.Dispose()
    }
    return [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
}

function Get-DeterministicGuestIp {
    param([string]$RoomName)

    $seed = "$RoomName|$([Environment]::MachineName)".ToUpperInvariant()
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($seed))
    } finally {
        $sha.Dispose()
    }
    $octet = 2 + ($bytes[0] % 253)
    return "10.144.144.$octet"
}

function ConvertTo-Base64Url {
    param([byte[]]$Bytes)

    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function ConvertFrom-Base64Url {
    param([string]$Value)

    $base64 = $Value.Replace('-', '+').Replace('_', '/')
    switch ($base64.Length % 4) {
        2 { $base64 += '==' }
        3 { $base64 += '=' }
    }
    return [Convert]::FromBase64String($base64)
}

# PEL1 relay IDs are permanent wire values, not UI indexes. ID 0 preserves
# the original fixed-IP codes. Never renumber or reuse a retired ID.
$script:InviteRelays = @(
    'tcp://101.251.179.30:11010',
    'tcp://easytier.weiai.org.cn:11010',
    'tcp://225284.xyz:11010',
    'tcp://p.gldhn.top:11010',
    'tcp://easytier-us.slarker.me:11010'
)

function Get-InviteChecksum([byte[]]$Bytes) {
    # CRC-16/CCITT-FALSE over all but the two trailing checksum bytes.
    $crc = 65535
    for ($i = 0; $i -lt $Bytes.Length - 2; $i++) {
        $crc = $crc -bxor ([int]$Bytes[$i] -shl 8)
        for ($bit = 0; $bit -lt 8; $bit++) {
            $poly = if ($crc -band 32768) { 0x1021 } else { 0 }
            $crc = (($crc -shl 1) -bxor $poly) -band 65535
        }
    }
    return $crc
}

function Assert-InviteRelay([string]$Address) {
    if ($Address.Length -gt 265 -or $Address -notmatch '^tcp://([a-z0-9.-]{1,253}):([0-9]{1,5})$' -or
        [int]$Matches[2] -lt 1 -or [int]$Matches[2] -gt 65535 -or
        [Uri]::CheckHostName($Matches[1]) -notin @('Dns','IPv4')) {
        throw '邀请码中的中转地址无效。'
    }
}

function New-InviteCode {
    param([psobject]$Room)

    # 8-byte ID | 32-byte secret | game port (BE) | relay ID + flag |
    # optional ASCII host:port for ID 127 | CRC (BE).
    $index = [Array]::IndexOf($script:InviteRelays, $Room.relay)
    $extra = [byte[]]@()
    if ($index -lt 0) {
        Assert-InviteRelay $Room.relay
        $index = 127
        $extra = [Text.Encoding]::ASCII.GetBytes($Room.relay.Substring(6))
    }
    $bytes = [byte[]]::new(45 + $extra.Length)
    $hex = $Room.room.Substring(3) + $Room.secret
    for ($i = 0; $i -lt 40; $i++) {
        $bytes[$i] = [Convert]::ToByte($hex.Substring(2 * $i, 2), 16)
    }
    $bytes[40] = $Room.port -shr 8
    $bytes[41] = $Room.port -band 255
    $bytes[42] = ($index -shl 1) -bor [int]$Room.relayOnly
    $extra.CopyTo($bytes, 43)
    $crc = Get-InviteChecksum $bytes
    $bytes[-2] = $crc -shr 8
    $bytes[-1] = $crc -band 255
    return 'PEL1.' + (ConvertTo-Base64Url -Bytes $bytes)
}

function Read-InviteCode {
    param([string]$Code)

    $clean = $Code -replace '\s', ''
    $invalid = '邀请码有误，请复制房主发来的完整 PEL1. 短码。'
    if ($clean -cnotmatch '^PEL1\.[A-Za-z0-9_-]{60,406}$') { throw $invalid }
    try { $bytes = [byte[]](ConvertFrom-Base64Url -Value $clean.Substring(5)) }
    catch { throw $invalid }
    $port = 256 * $bytes[40] + $bytes[41]
    $index = $bytes[42] -shr 1
    if (-not $port -or (ConvertTo-Base64Url $bytes) -cne $clean.Substring(5) -or
        (Get-InviteChecksum $bytes) -ne (256 * $bytes[-2] + $bytes[-1])) { throw $invalid }
    if ($index -eq 127) {
        $address = 'tcp://' + [Text.Encoding]::ASCII.GetString($bytes, 43, $bytes.Length - 45)
        Assert-InviteRelay $address
    } elseif ($index -lt $script:InviteRelays.Count -and $bytes.Length -eq 45) {
        $address = $script:InviteRelays[$index]
    } else { throw $invalid }
    $hex = [BitConverter]::ToString($bytes, 0, 40).Replace('-', '').ToLowerInvariant()
    return [pscustomobject]@{
        version = 1
        edition = 'java'
        room = 'mc-' + $hex.Substring(0, 16)
        secret = $hex.Substring(16)
        relay = $address
        relayOnly = [bool]($bytes[42] -band 1)
        host = $script:HostVirtualIp
        port = $port
    }
}

function Write-Utf8File {
    param(
        [string]$Path,
        [string]$Content
    )

    $encoding = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($Path, $Content, $encoding)
}

function Get-StatePath {
    param([string]$Root)

    return Join-Path $Root 'session.json'
}

function Read-Session {
    param([string]$Root)

    $statePath = Get-StatePath -Root $Root
    if (-not (Test-Path -LiteralPath $statePath)) {
        return $null
    }
    try {
        return Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    } catch {
        return $null
    }
}

function Save-Session {
    param(
        [string]$Root,
        [psobject]$Session
    )

    $statePath = Get-StatePath -Root $Root
    Write-Utf8File -Path $statePath -Content ($Session | ConvertTo-Json -Depth 8)
}

function Get-OwnedProcess {
    param([psobject]$Session)

    if (-not $Session -or -not $Session.pid) {
        return $null
    }

    $process = Get-Process -Id ([int]$Session.pid) -ErrorAction SilentlyContinue
    if (-not $process) {
        return $null
    }

    try {
        $expected = [IO.Path]::GetFullPath([string]$Session.corePath)
        $actual = [IO.Path]::GetFullPath($process.Path)
        if ($actual -ne $expected -or [IO.Path]::GetFileName($actual) -ne 'easytier-core.exe') {
            return $null
        }
        if ($EasyTierDirectory -and $expected -ne [IO.Path]::GetFullPath((Join-Path $EasyTierDirectory 'easytier-core.exe'))) { return $null }
        if ($Session.PSObject.Properties['processStartedAt'] -and
            [string]$Session.processStartedAt -ne [string]$process.StartTime.ToUniversalTime().Ticks) { return $null }
    } catch {
        return $null # Never stop a process whose identity could not be verified.
    }
    return $process
}

function Stop-RelaySession {
    param(
        [string]$Root,
        [psobject]$Session
    )

    if (-not $Session) {
        $Session = Read-Session -Root $Root
    }
    if (-not $Session) {
        return $false
    }

    $process = Get-OwnedProcess -Session $Session
    if ($process) {
        Stop-Process -Id $process.Id -Force
        Wait-Process -Id $process.Id -Timeout 5 -ErrorAction SilentlyContinue
    }

    $statePath = Get-StatePath -Root $Root
    if (Test-Path -LiteralPath $statePath) {
        Remove-Item -LiteralPath $statePath -Force
    }
    return [bool]$process
}

function Test-TcpEndpoint {
    param(
        [string]$Uri,
        [int]$TimeoutMilliseconds = 4000
    )

    $parsed = [Uri]$Uri
    if ($parsed.Scheme -ne 'tcp') {
        throw "Only tcp:// relay URIs are supported by doctor mode: $Uri"
    }

    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $addresses = [Net.Dns]::GetHostAddresses($parsed.Host) |
            Sort-Object @{ Expression = { if ($_.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork) { 0 } else { 1 } } }
        foreach ($address in $addresses) {
            $client = [Net.Sockets.TcpClient]::new($address.AddressFamily)
            $attempt = [Diagnostics.Stopwatch]::StartNew()
            try {
                $connect = $client.BeginConnect($address, $parsed.Port, $null, $null)
                if ($connect.AsyncWaitHandle.WaitOne($TimeoutMilliseconds)) {
                    $client.EndConnect($connect)
                    $attempt.Stop()
                    return [pscustomobject]@{
                        Uri = $Uri
                        Connected = $true
                        LatencyMs = $attempt.ElapsedMilliseconds
                        Address = $address.IPAddressToString
                    }
                }
            } catch {
            } finally {
                $client.Dispose()
            }
        }
        return [pscustomobject]@{
            Uri = $Uri
            Connected = $false
            LatencyMs = $watch.ElapsedMilliseconds
            Address = ''
        }
    } catch {
        return [pscustomobject]@{
            Uri = $Uri
            Connected = $false
            LatencyMs = $watch.ElapsedMilliseconds
            Address = ''
        }
    }
}

function Install-EasyTier {
    param([string]$Root)

    $toolsRoot = Join-Path $Root 'tools'
    $target = Join-Path $toolsRoot "easytier-$($script:EasyTierVersion)"
    $core = Join-Path $target 'easytier-core.exe'
    $cli = Join-Path $target 'easytier-cli.exe'
    if (-not $ForceDownload -and (Test-Path -LiteralPath $core) -and (Test-Path -LiteralPath $cli)) {
        return $target
    }

    New-Item -ItemType Directory -Path $toolsRoot -Force | Out-Null
    $cache = Join-Path $toolsRoot 'cache'
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    $zip = Join-Path $cache $script:EasyTierAsset

    if ($ForceDownload -or -not (Test-Path -LiteralPath $zip)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Write-Output "Downloading EasyTier $($script:EasyTierVersion)..."
        Invoke-WebRequest -Uri $script:EasyTierUrl -OutFile $zip -UseBasicParsing
    }

    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
    if ($hash -ne $script:EasyTierSha256) {
        Remove-Item -LiteralPath $zip -Force
        throw "EasyTier archive checksum mismatch. Expected $($script:EasyTierSha256), got $hash."
    }

    $extract = Join-Path $toolsRoot 'extract'
    if (Test-Path -LiteralPath $extract) {
        Remove-Item -LiteralPath $extract -Recurse -Force
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
    $sourceCore = Get-ChildItem -LiteralPath $extract -Filter 'easytier-core.exe' -Recurse | Select-Object -First 1
    if (-not $sourceCore) {
        throw 'The EasyTier archive does not contain easytier-core.exe.'
    }

    if (Test-Path -LiteralPath $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item -Path (Join-Path $sourceCore.Directory.FullName '*') -Destination $target -Recurse -Force
    return $target
}

function Resolve-EasyTier {
    param([string]$Root)

    $candidates = New-Object Collections.Generic.List[string]
    if ($EasyTierDirectory) {
        $candidates.Add([IO.Path]::GetFullPath($EasyTierDirectory))
    }
    if ($env:MCEASYRELAY_EASYTIER_DIR) {
        $candidates.Add([IO.Path]::GetFullPath($env:MCEASYRELAY_EASYTIER_DIR))
    }
    $candidates.Add((Join-Path $Root "tools\easytier-$($script:EasyTierVersion)"))
    $candidates.Add((Join-Path $PSScriptRoot "tools\easytier-$($script:EasyTierVersion)"))

    foreach ($candidate in $candidates) {
        if ((Test-Path -LiteralPath (Join-Path $candidate 'easytier-core.exe')) -and
            (Test-Path -LiteralPath (Join-Path $candidate 'easytier-cli.exe'))) {
            return $candidate
        }
    }
    return Install-EasyTier -Root $Root
}

function Test-PortPairAvailable {
    param([int]$Port)

    $tcp = $null
    $udp = $null
    try {
        $tcp = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Any, $Port)
        $tcp.ExclusiveAddressUse = $true
        $tcp.Start()
        $udp = New-Object Net.Sockets.UdpClient
        $udp.Client.ExclusiveAddressUse = $true
        $udp.Client.Bind((New-Object Net.IPEndPoint([Net.IPAddress]::Any, $Port)))
        return $true
    } catch {
        return $false
    } finally {
        if ($udp) { $udp.Dispose() }
        if ($tcp) { $tcp.Stop() }
    }
}

function Get-FreePortPair {
    param(
        [int[]]$ExcludedPorts = @()
    )

    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $port = Get-Random -Minimum 20000 -Maximum 50000
        if ($ExcludedPorts -contains $port) {
            continue
        }
        if (Test-PortPairAvailable -Port $port) {
            return $port
        }
    }
    throw 'Could not find a free TCP/UDP port pair.'
}

function Quote-ProcessArgument {
    param([string]$Value)

    if ($Value -match '[\s"]') {
        return '"' + ($Value.Replace('"', '\"')) + '"'
    }
    return $Value
}

function Start-EasyTierCore {
    param(
        [string]$Root,
        [string[]]$EasyTierArgs
    )

    $bin = Resolve-EasyTier -Root $Root
    $core = Join-Path $bin 'easytier-core.exe'
    $cli = Join-Path $bin 'easytier-cli.exe'
    $logs = Join-Path $Root 'logs'
    New-Item -ItemType Directory -Path $logs -Force | Out-Null
    $stdout = Join-Path $logs 'easytier.out.log'
    $stderr = Join-Path $logs 'easytier.err.log'
    $argumentLine = (($EasyTierArgs | ForEach-Object { Quote-ProcessArgument -Value $_ }) -join ' ')

    try { $processId = [MCEasyRelay.ProcessHost]::Start($core, $argumentLine, $bin, $stdout, $stderr) }
    catch { throw "[core-start] 无法启动 EasyTier 核心，请检查文件是否被占用或被拦截：$($_.Exception.GetBaseException().Message)" }
    $process = $null
    for ($attempt = 0; $attempt -lt 20 -and -not $process; $attempt++) {
        $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
        if (-not $process) {
            Start-Sleep -Milliseconds 50
        }
    }
    if (-not $process) {
        $errorTail = Get-Content -LiteralPath $stderr -Tail 20 -ErrorAction SilentlyContinue
        throw "[core-start] EasyTier 核心在启动时退出。`n$($errorTail -join "`n")"
    }

    return [pscustomobject]@{
        Process = $process
        Core = $core
        Cli = $cli
        Stdout = $stdout
        Stderr = $stderr
    }
}

function Get-CoreInitializationFailure {
    param($Started, [string]$Fallback)
    $errors = Get-Content -LiteralPath $Started.Stderr -Raw -ErrorAction SilentlyContinue
    if ($errors -match 'listener[^\r\n]*10048|10048[^\r\n]*listener') {
        return '[port-in-use] EasyTier 内部监听或管理端口发生冲突，请重试；用户指定的游戏端口未被自动更改。'
    }
    $Started.Process.Refresh()
    if ($Started.Process.HasExited) { return "[core-start] EasyTier 核心在初始化期间退出，退出码 $($Started.Process.ExitCode)，请查看 easytier.err.log。" }
    return $Fallback
}

function Invoke-EasyTierCli {
    param(
        [string]$Cli,
        [int]$RpcPort,
        [string[]]$CliArgs,
        [int]$TimeoutMilliseconds = 3000
    )

    $argumentLine = (($CliArgs | ForEach-Object { Quote-ProcessArgument -Value $_ }) -join ' ')
    $process = New-Object Diagnostics.Process
    $process.StartInfo = New-Object Diagnostics.ProcessStartInfo
    $process.StartInfo.FileName = $Cli
    $process.StartInfo.Arguments = "-p " + (Quote-ProcessArgument -Value "127.0.0.1:$RpcPort") + " " + $argumentLine
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.CreateNoWindow = $true
    $process.StartInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $process.StartInfo.RedirectStandardOutput = $true
    $process.StartInfo.RedirectStandardError = $true
    $process.StartInfo.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
    $process.StartInfo.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
    $script:LastCliError = ''
    try {
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutMilliseconds)) {
            $script:LastCliError = 'EasyTier CLI timed out'
            try {
                $process.Kill()
                $process.WaitForExit(1000) | Out-Null
            } catch {
            }
            return ''
        }
        $process.WaitForExit()
        # Keep diagnostics separate from stdout, which may contain JSON.
        $script:LastCliError = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { return '' }
        return $stdout.GetAwaiter().GetResult()
    } finally {
        $process.Dispose()
    }
}

function Wait-ForRoute {
    param(
        [string]$Cli,
        [int]$RpcPort,
        [string]$HostIp,
        [Diagnostics.Process]$Process,
        [int]$TimeoutSeconds = 30
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            return $false
        }
        $route = Invoke-EasyTierCli -Cli $Cli -RpcPort $RpcPort -CliArgs @('-o', 'json', 'route')
        if ($route -match [Regex]::Escape($HostIp)) {
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Test-RelayPeer {
    param(
        [string]$Cli,
        [int]$RpcPort
    )

    $json = Invoke-EasyTierCli -Cli $Cli -RpcPort $RpcPort `
        -CliArgs @('-o', 'json', 'peer', 'list') -TimeoutMilliseconds 3000
    if (-not $json) {
        return $false
    }

    try {
        # Assign the parsed array directly. Windows PowerShell 5.1's pipeline
        # wraps ConvertFrom-Json arrays differently from PowerShell 7.
        $peers = ConvertFrom-Json -InputObject $json
        foreach ($peer in $peers) {
            # A connected public relay need not advertise a hostname.
            $cost = $peer.PSObject.Properties['cost']
            $tunnel = $peer.PSObject.Properties['tunnel_proto']
            if ($cost -and [string]$cost.Value -ne 'Local' -and $tunnel -and
                -not [string]::IsNullOrWhiteSpace([string]$tunnel.Value) -and [string]$tunnel.Value -ne '-') {
                return $true
            }
        }
    } catch {
        return $false
    }
    return $false
}

function Wait-ForRelayPeer {
    param(
        [string]$Cli,
        [int]$RpcPort,
        [Diagnostics.Process]$Process,
        [int]$TimeoutSeconds = 30,
        [string]$DiagnosticsDirectory
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $Process.Refresh()
        if ($Process.HasExited) {
            return $false
        }
        if (Test-RelayPeer -Cli $Cli -RpcPort $RpcPort) {
            return $true
        }
        Start-Sleep -Milliseconds 500
    }
    if ($DiagnosticsDirectory) {
        $snapshot = Invoke-EasyTierCli -Cli $Cli -RpcPort $RpcPort -CliArgs @('-o', 'json', 'peer', 'list')
        $cliError = if (Get-Variable -Name LastCliError -Scope Script -ErrorAction SilentlyContinue) { $script:LastCliError } else { '' }
        Write-Utf8File -Path (Join-Path $DiagnosticsDirectory 'relay-check.log') -Content ("PEERS:`n$snapshot`nCLI STDERR:`n$cliError")
    }
    return $false
}

function New-Room {
    param([bool]$ForceRelay)

    return [ordered]@{
        version = 1
        edition = 'java'
        room = 'mc-' + (Get-RandomToken -ByteCount 8)
        secret = Get-RandomToken -ByteCount 32
        relay = $Relay
        relayOnly = $ForceRelay
        host = $script:HostVirtualIp
        port = $MinecraftPort
        createdAt = [DateTime]::UtcNow.ToString('o')
    }
}

function Start-RelayHost {
    param([string]$Relay, [int]$HandshakeSeconds = 30)
    $root = Resolve-DataDirectory
    $existing = Read-Session -Root $root
    if (Get-OwnedProcess -Session $existing) {
        if ($existing.role -ne 'host') { throw '[session-active] 已有正在运行的好友会话，请先结束联机。' }
        Write-Output "A host session is already running."
        Write-Output "PID=$($existing.pid)"
        Write-Output "MINECRAFT_PORT=$($existing.room.port)"
        Write-Output "JOIN_ADDRESS=127.0.0.1:$($existing.room.port)"
        Write-Output "RELAY=$($existing.room.relay)"
        Write-Output "INVITE=$($existing.invite)"
        return
    }
    if ($existing) {
        Stop-RelaySession -Root $root -Session $existing | Out-Null
    }

    $room = New-Room -ForceRelay ([bool]$RelayOnly)
    # Bind port zero in the core itself, avoiding the probe/release/bind race.
    $listenPort = 0
    $rpcPort = Get-FreePortPair -ExcludedPorts @($MinecraftPort, $listenPort)
    $invite = New-InviteCode -Room $room

    $easyTierArgs = @(
        '--network-name', $room.room,
        '--network-secret', $room.secret,
        '--ipv4', $room.host,
        '--no-tun', 'true',
        '--listeners', "tcp://0.0.0.0:$listenPort", "udp://0.0.0.0:$listenPort",
        '--disable-ipv6', 'true',
        '--bind-device', 'false',
        '--stun-servers-v6',
        '--latency-first', 'true',
        '--peers', $Relay,
        '--hostname', ([Environment]::MachineName),
        '--rpc-portal', "127.0.0.1:$rpcPort",
        '--console-log-level', 'warn',
        '--file-log-level', 'warn',
        '--file-log-dir', (Join-Path $root 'logs')
    )
    if ($RelayOnly) {
        $easyTierArgs += @('--disable-p2p', 'true')
    }

    $started = Start-EasyTierCore -Root $root -EasyTierArgs $easyTierArgs
    $session = [ordered]@{
        role = 'host'
        pid = $started.Process.Id
        processStartedAt = [string]$started.Process.StartTime.ToUniversalTime().Ticks
        corePath = $started.Core
        cliPath = $started.Cli
        rpcPort = $rpcPort
        listenPort = $listenPort
        dataDirectory = $root
        room = $room
        invite = $invite
        startedAt = [DateTime]::UtcNow.ToString('o')
        errors = $started.Stderr
    }
    try {
        Save-Session -Root $root -Session $session
        $ready = Wait-ForRoute -Cli $started.Cli -RpcPort $rpcPort -HostIp $room.host -Process $started.Process -TimeoutSeconds 15
        if (-not $ready) {
            throw (Get-CoreInitializationFailure $started '[initialization-timeout] EasyTier 核心仍在运行，但本机管理接口或本机路由未在 15 秒内就绪。')
        }
        $relayReady = Wait-ForRelayPeer -Cli $started.Cli -RpcPort $rpcPort `
            -Process $started.Process -TimeoutSeconds $HandshakeSeconds -DiagnosticsDirectory (Join-Path $root 'logs')
        if (-not $relayReady) {
            throw "[network-connect] 本机已就绪，但与中转 $Relay 的握手超时。请检查网络或更换中转节点。"
        }

        if ($InviteFile) {
            $invitePath = [IO.Path]::GetFullPath($InviteFile)
            $inviteParent = [IO.Path]::GetDirectoryName($invitePath)
            if ($inviteParent -and -not (Test-Path -LiteralPath $inviteParent)) {
                New-Item -ItemType Directory -Path $inviteParent -Force | Out-Null
            }
            Write-Utf8File -Path $invitePath -Content $invite
        }
        if ($CopyInvite) {
            Set-Clipboard -Value $invite
        }

        Write-Output "Minecraft relay host is running."
        Write-Output "MINECRAFT_PORT=$($room.port)"
        Write-Output "HOST_VIRTUAL_IP=$($room.host)"
        Write-Output "RELAY=$Relay"
        Write-Output "RELAY_ONLY=$RelayOnly"
        Write-Output "SESSION_PID=$($started.Process.Id)"
        Write-Output "INVITE=$invite"
        if ($InviteFile) {
            Write-Output "INVITE_FILE=$([IO.Path]::GetFullPath($InviteFile))"
        }
        Write-Output "Stop with: .\mc-relay.ps1 stop -DataDirectory `"$root`""
    } catch {
        $errorTail = Get-Content -LiteralPath $started.Stderr -Tail 30 -ErrorAction SilentlyContinue
        Stop-RelaySession -Root $root -Session $session | Out-Null
        if ($errorTail) {
            throw "$($_.Exception.Message)`n$($errorTail -join "`n")"
        }
        throw
    }
}

function Start-RelayJoin {
    $root = Resolve-DataDirectory
    $code = $Invite
    if (-not $code -and $InviteFile) {
        if (-not (Test-Path -LiteralPath $InviteFile)) {
            throw "Invite file not found: $InviteFile"
        }
        $code = (Get-Content -LiteralPath $InviteFile -Raw).Trim()
    }
    if (-not $code) {
        throw 'Join requires -Invite or -InviteFile.'
    }

    $room = Read-InviteCode -Code $code
    $existing = Read-Session -Root $root
    if (Get-OwnedProcess -Session $existing) {
        if ($existing.role -eq 'join' -and $existing.invite -eq $code -and [int]$existing.localPort -eq $LocalPort) {
            Write-Output "PID=$($existing.pid)"
            Write-Output "SERVER_ADDRESS=127.0.0.1:$LocalPort"
            Write-Output "GUEST_VIRTUAL_IP=$($existing.guestIp)"
            return
        }
        throw '[session-active] 已有正在运行的联机会话，请先结束联机再加入其他房间。'
    }
    if ($existing) {
        Stop-RelaySession -Root $root -Session $existing | Out-Null
    }

    if (-not (Test-PortPairAvailable -Port $LocalPort)) {
        throw "[port-in-use] 本地连接端口 $LocalPort 已被占用，请选择其他端口。"
    }

    $listenPort = 0
    $rpcPort = Get-FreePortPair -ExcludedPorts @($LocalPort, $listenPort)
    if ($GuestIp) {
        if ($GuestIp -notmatch '^10\.144\.144\.(\d{1,3})$') {
            throw 'GuestIp must be 10.144.144.2 through 10.144.144.254.'
        }
        $guestOctet = [int]$Matches[1]
        if ($guestOctet -lt 2 -or $guestOctet -gt 254) {
            throw 'GuestIp must be 10.144.144.2 through 10.144.144.254.'
        }
        $assignedGuestIp = $GuestIp
    } else {
        $assignedGuestIp = Get-DeterministicGuestIp -RoomName $room.room
    }
    $destination = "tcp://127.0.0.1:$LocalPort/$($room.host):$($room.port)"
    $easyTierArgs = @(
        '--network-name', $room.room,
        '--network-secret', $room.secret,
        '--ipv4', $assignedGuestIp,
        '--no-tun', 'true',
        '--listeners', "tcp://0.0.0.0:$listenPort", "udp://0.0.0.0:$listenPort",
        '--disable-ipv6', 'true',
        '--bind-device', 'false',
        '--stun-servers-v6',
        '--latency-first', 'true',
        '--peers', $room.relay,
        '--port-forward', $destination,
        '--hostname', ([Environment]::MachineName),
        '--rpc-portal', "127.0.0.1:$rpcPort",
        '--console-log-level', 'warn',
        '--file-log-level', 'warn',
        '--file-log-dir', (Join-Path $root 'logs')
    )
    if ($room.relayOnly) {
        $easyTierArgs += @('--disable-p2p', 'true')
    }

    $started = Start-EasyTierCore -Root $root -EasyTierArgs $easyTierArgs
    $session = [ordered]@{
        role = 'join'
        pid = $started.Process.Id
        processStartedAt = [string]$started.Process.StartTime.ToUniversalTime().Ticks
        corePath = $started.Core
        cliPath = $started.Cli
        rpcPort = $rpcPort
        listenPort = $listenPort
        localPort = $LocalPort
        guestIp = $assignedGuestIp
        dataDirectory = $root
        room = $room
        invite = $code
        startedAt = [DateTime]::UtcNow.ToString('o')
        errors = $started.Stderr
    }
    try {
        Save-Session -Root $root -Session $session
        $ready = Wait-ForRoute -Cli $started.Cli -RpcPort $rpcPort -HostIp $room.host -Process $started.Process -TimeoutSeconds 30
        if (-not $ready) {
            $failure = if ($script:LastCliError) { "[initialization-timeout] 本机 EasyTier 管理接口未就绪：$script:LastCliError" } else { '[network-connect] 未在 30 秒内找到房主，请确认房主的 PEL 保持打开、邀请码有效及双方中转连接正常。' }
            throw (Get-CoreInitializationFailure $started $failure)
        }
        $relayReady = Wait-ForRelayPeer -Cli $started.Cli -RpcPort $rpcPort `
            -Process $started.Process -TimeoutSeconds 30 -DiagnosticsDirectory (Join-Path $root 'logs')
        if (-not $relayReady) {
            throw '[network-connect] 已发现房主，但中转连接检查失败。'
        }

        Write-Output "Joined the Minecraft relay room."
        Write-Output "SERVER_ADDRESS=127.0.0.1:$LocalPort"
        Write-Output "HOST_VIRTUAL_IP=$($room.host)"
        Write-Output "MINECRAFT_PORT=$($room.port)"
        Write-Output "GUEST_VIRTUAL_IP=$($assignedGuestIp)"
        Write-Output "RELAY=$($room.relay)"
        Write-Output "RELAY_ONLY=$($room.relayOnly)"
        Write-Output "SESSION_PID=$($started.Process.Id)"
        Write-Output "In Minecraft Java Edition, add server 127.0.0.1:$LocalPort"
        Write-Output "Stop with: .\mc-relay.ps1 stop -DataDirectory `"$root`""
    } catch {
        $errorTail = Get-Content -LiteralPath $started.Stderr -Tail 30 -ErrorAction SilentlyContinue
        Stop-RelaySession -Root $root -Session $session | Out-Null
        if ($errorTail) {
            throw "$($_.Exception.Message)`n$($errorTail -join "`n")"
        }
        throw
    }
}

function Show-RelayStatus {
    $root = Resolve-DataDirectory
    $session = Read-Session -Root $root
    if (-not $session) {
        Write-Output 'No relay session is recorded.'
        return
    }

    $process = Get-OwnedProcess -Session $session
    Write-Output "ROLE=$($session.role)"
    Write-Output "RUNNING=$([bool]$process)"
    Write-Output "PID=$($session.pid)"
    Write-Output "ROOM=$($session.room.room)"
    Write-Output "RELAY=$($session.room.relay)"
    if ($session.role -eq 'join') {
        Write-Output "GUEST_VIRTUAL_IP=$($session.guestIp)"
        Write-Output "SERVER_ADDRESS=127.0.0.1:$($session.localPort)"
    } else {
        Write-Output "MINECRAFT_PORT=$($session.room.port)"
        Write-Output "INVITE=$($session.invite)"
    }

    if ($process) {
        Write-Output '--- PEERS ---'
        Invoke-EasyTierCli -Cli $session.cliPath -RpcPort $session.rpcPort -CliArgs @('--no-trunc', 'peer', 'list')
    } else {
        Write-Output "LAST_ERROR=$($session.errors)"
    }
}

function Invoke-RelayDoctor {
    Write-Output "Module version: $($script:ModuleVersion)"
    Write-Output "EasyTier version: $($script:EasyTierVersion)"
    Write-Output 'Testing relay TCP connectivity...'
    $result = Test-TcpEndpoint -Uri $Relay
    Write-Output "RELAY=$Relay"
    Write-Output "TCP_CONNECTED=$($result.Connected)"
    Write-Output "TCP_LATENCY_MS=$($result.LatencyMs)"
    Write-Output "TCP_REMOTE_ADDRESS=$($result.Address)"

    try {
        $root = Resolve-DataDirectory
        $bin = Resolve-EasyTier -Root $root
        Write-Output "EASYTIER_DIR=$bin"
        $coreVersion = (& (Join-Path $bin 'easytier-core.exe') -V 2>&1) -join ''
        Write-Output "EASYTIER_VERSION=$coreVersion"
    } catch {
        Write-Output "EASYTIER_ERROR=$($_.Exception.Message)"
    }
}

# Optional deployment overrides. Never change a guest's invitation or an explicit -Relay.
$fallbackRelay = $script:InviteRelays[0]
if ($Action -in @('host','doctor') -and -not $PSBoundParameters.ContainsKey('Relay')) {
    if ($env:PEL_RELAY) {
        $Relay = $env:PEL_RELAY
        $fallbackRelay = $null
    }
    if ($env:PEL_RELAY_FALLBACK) { $fallbackRelay = $env:PEL_RELAY_FALLBACK }
}

$operationLock = $null
try {
    if ($Action -in @('host','doctor')) {
        foreach ($endpoint in @($Relay,$fallbackRelay)) {
            if ($null -eq $endpoint) { continue }
            if ($endpoint -notmatch '^tcp://[a-zA-Z0-9.-]+:[0-9]{1,5}$' -or
                -not [Uri]::IsWellFormedUriString($endpoint, [UriKind]::Absolute) -or ([Uri]$endpoint).Port -lt 1) {
                throw '[relay-config] 中转地址无效，请使用 tcp://主机名:端口。'
            }
        }
    }
    if ($Action -in @('host','join','stop')) {
        $lockRoot = Resolve-DataDirectory
        try { $operationLock = [IO.File]::Open((Join-Path $lockRoot 'operation.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
        catch { throw '[session-busy] 此联机目录正在执行其他操作，请稍候再试。' }
    }
    switch ($Action) {
        'probe' {
            # Exercise script loading, Add-Type and the bundled executable without
            # creating a room, modifying a session or contacting the relay.
            $core = Join-Path $EasyTierDirectory 'easytier-core.exe'
            if (-not (Test-Path -LiteralPath $core)) { throw 'Bundled EasyTier executable is missing.' }
            $version = (& $core -V 2>&1) -join ''
            if ($LASTEXITCODE -ne 0) { throw "EasyTier version check failed: $LASTEXITCODE $version" }
            Write-Output 'PEL_POWERSHELL_OK'
        }
        'host' {
            if (-not $fallbackRelay -or $fallbackRelay -eq $Relay -or $PSBoundParameters.ContainsKey('Relay')) {
                Start-RelayHost -Relay $Relay
            } else {
                # Deployment overrides must never spill over to other public nodes.
                $candidates = @($Relay, $fallbackRelay)
                $custom = $env:PEL_RELAY -or $env:PEL_RELAY_FALLBACK
                if (-not $custom) {
                    $candidates += @($script:InviteRelays | Select-Object -Skip 2)
                }
                $elapsed = [Diagnostics.Stopwatch]::StartNew()
                for ($i = 0; $i -lt $candidates.Count; $i++) {
                    # Leave time for core startup and cleanup within PEL's 90s host timeout.
                    $seconds = if (-not $custom) { 8 } elseif ($i -eq 0) { 12 } else { 18 }
                    try {
                        Start-RelayHost -Relay $candidates[$i] -HandshakeSeconds $seconds
                        break
                    } catch {
                        # Start-RelayHost stops the previous core before reporting a failed handshake.
                        if (-not $_.Exception.Message.StartsWith('[network-connect]') -or
                            $i -eq ($candidates.Count - 1) -or $elapsed.Elapsed.TotalSeconds -ge 55) { throw }
                    }
                }
            }
        }
        'join' { Start-RelayJoin }
        'status' { Show-RelayStatus }
        'stop' {
            $root = Resolve-DataDirectory
            $session = Read-Session -Root $root
            $stopped = Stop-RelaySession -Root $root -Session $session
            if ($stopped) {
                Write-Output 'Relay session stopped.'
            } else {
                Write-Output 'No owned relay process was running.'
            }
        }
        'doctor' { Invoke-RelayDoctor }
    }
} catch {
    # Preserve Unicode across Windows PowerShell OEM code pages.
    $json = ConvertTo-Json -InputObject $_.Exception.Message -Compress
    $ascii = [regex]::Replace($json, '[^\x00-\x7f]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
    [Console]::Error.WriteLine('PEL_ERROR=' + $ascii)
    exit 1
} finally {
    if ($operationLock) { $operationLock.Dispose() }
}
