using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Pel
{
    internal static partial class BedrockGame
    {
        private const int DeploymentTimeoutMs = 40 * 60 * 1000;

        internal static BedrockRegistration ConfirmDeployment(string expectedVersion = null)
        {
            // The OS has committed. Bound the refresh separately from the user's cancel token.
            using (var timeout = new CancellationTokenSource(45000))
            {
                try
                {
                    // After DONE, the current user's registration can still show
                    // the old version or no package. Only repeat the read, never
                    // AddPackageAsync. A move has no version transition to wait for.
                    if (BedrockRegistration.TryVersion(expectedVersion, out var target))
                    {
                        foreach (int delay in new[] { 500, 1500 })
                        {
                            var state = Query(true, ct: timeout.Token);
                            if (state.Problem.Length > 0 || (state.Installed.Length > 0 && Version.Parse(state.Installed) >= target))
                                return state;
                            if (timeout.Token.WaitHandle.WaitOne(delay)) timeout.Token.ThrowIfCancellationRequested();
                        }
                    }
                    return Query(true, ct: timeout.Token, requireInstalled: true);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("系统已结束部署，但查询安装结果超时，请刷新基岩版页面核对。");
                }
            }
        }

        private static void RunDeploymentScript(string script, bool moving, Dictionary<string, string> env,
            Action<InstallProgress> report, CancellationToken ct, int timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var eventName = @"Local\PEL-Bedrock-" + Guid.NewGuid().ToString("N");
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, eventName))
            {
                env["PEL_BEDROCK_CANCEL"] = eventName;
                var monitor = new DeploymentMonitor(moving, report, stop);
                monitor.Report();
                var result = RunPowerShell(script, timeoutMs, env, monitor, ct);
                monitor.Complete(result.ExitCode, ct);
            }
        }

        // Only the stdout reader writes the protocol fields. The waiting worker
        // publishes snapshots; it checks terminal markers after both pipes drain.
        private sealed class DeploymentMonitor
        {
            private readonly bool moving;
            private readonly Action<InstallProgress> report;
            private readonly EventWaitHandle stop;
            private readonly Stopwatch elapsed = Stopwatch.StartNew();
            private volatile bool started;
            private volatile int percent;
            private bool done, cancelled, timedOut;
            private string failure;
            private int lastSecond = -1;
            private int lastPercent;

            internal DeploymentMonitor(bool moving, Action<InstallProgress> report, EventWaitHandle stop)
            {
                this.moving = moving;
                this.report = report;
                this.stop = stop;
            }

            internal void ReadLine(string line)
            {
                var text = line.Trim();
                if (text == "START") started = true;
                else if (text == "DONE") done = true;
                else if (text == "CANCELLED") cancelled = true;
                else if (text.StartsWith("ERROR ", StringComparison.Ordinal)) failure = text.Substring(6);
                else if (text.StartsWith("PROGRESS ", StringComparison.Ordinal))
                {
                    int value;
                    if (int.TryParse(text.Substring(9), out value) && value > percent && value <= 100)
                        percent = value;
                }
            }

            internal void Report(bool finalizing = false)
            {
                int seconds = (int)elapsed.Elapsed.TotalSeconds;
                int pct = finalizing ? 100 : percent;
                if (!finalizing && lastSecond == seconds && lastPercent == pct) return;
                lastSecond = seconds;
                lastPercent = pct;
                string status = finalizing ? (moving ? "正在确认移动结果" : "正在确认安装结果")
                    : timedOut ? "等待超时，正在请求 Windows 取消"
                    : !moving && pct >= 99 ? "Windows 正在完成安装，请勿重复安装"
                    : pct > 0 ? (moving ? "Windows 正在移动" : "Windows 正在安装")
                    : started ? "已提交给 Windows" : (moving ? "Windows 正在准备移动游戏" : "Windows 正在准备安装");
                report?.Invoke(new InstallProgress
                {
                    Phase = moving ? "移动安装位置" : "安装到系统",
                    DeploymentStatus = status, DeploymentSeconds = seconds, DeploymentFinalizing = finalizing,
                    Done = pct, Total = pct > 0 ? 100 : 0,
                    OverallPercent = finalizing ? 99 : moving ? 5 + 90.0 * pct / 100 : 85 + 14.0 * pct / 100
                });
            }

            internal void WaitForExit(Process process, int timeoutMs, CancellationToken ct)
            {
                long cancelAt = -1;
                while (!process.WaitForExit(250))
                {
                    long now = elapsed.ElapsedMilliseconds;
                    if (cancelAt < 0 && (ct.IsCancellationRequested || now >= timeoutMs))
                    {
                        timedOut = !ct.IsCancellationRequested;
                        cancelAt = now;
                        stop.Set();
                    }
                    else if (cancelAt >= 0 && now - cancelAt >= 15000)
                    {
                        try { process.Kill(); } catch { }
                        const string unknown = "Windows 未确认取消，部署可能仍在继续。请刷新基岩版页面核对结果。";
                        if (timedOut) throw new TimeoutException("等待 Windows 处理的时间过长。" + unknown);
                        throw new IOException(unknown);
                    }
                    Report();
                }
            }

            internal void Complete(int exitCode, CancellationToken ct)
            {
                var prefix = moving ? "移动基岩版安装位置失败：" : "基岩版安装失败：";
                if (failure != null) throw new IOException(prefix + DescribeDeploymentError(failure));
                if (cancelled)
                {
                    if (timedOut) throw new TimeoutException(prefix + "Windows 处理时间过长，已取消。");
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    throw new IOException(prefix + "Windows 已取消操作。");
                }
                if (exitCode != 0 || !done)
                    throw new IOException(prefix + "未收到 Windows 部署完成确认（进程退出码 " + exitCode + "），请刷新核对结果。");
                Report(true);
            }
        }

        // Progress is a delegate, not the latest percentage. Feed AsTask a CLR
        // IProgress<T> backed by a concurrent queue: WinRT callbacks may run on
        // threads that have no PowerShell runspace. Never run script blocks there.
        private const string DeploymentSetup = @"
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
function Emit([string]$s) { [Console]::Out.WriteLine($s); [Console]::Out.Flush() }
try {
  $stop = [Threading.EventWaitHandle]::OpenExisting($env:PEL_BEDROCK_CANCEL)
  if ($stop.WaitOne(0)) { Emit 'CANCELLED'; exit 0 }
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $dr = [Windows.Management.Deployment.DeploymentResult, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $dp = [Windows.Management.Deployment.DeploymentProgress, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 3 -and
    $_.GetParameters()[0].ParameterType.Name -like 'IAsyncOperationWithProgress*'
  } | Select-Object -First 1
  if (-not $asTask) { throw 'AsTask with progress not found' }
  $closed=$asTask.MakeGenericMethod($dr,$dp)
  $qType=[Collections.Concurrent.ConcurrentQueue[int]].GetGenericTypeDefinition().MakeGenericType($dp)
  $q=[Activator]::CreateInstance($qType)
  $aType=[Action[int]].GetGenericTypeDefinition().MakeGenericType($dp)
  $enqueue=[Delegate]::CreateDelegate($aType,$q,$qType.GetMethod('Enqueue'))
  $pType=[System.Progress[int]].GetGenericTypeDefinition().MakeGenericType($dp)
  $sink=[Activator]::CreateInstance($pType,[object[]]@($enqueue))
  $cts=[Threading.CancellationTokenSource]::new()
";

        private const string DeploymentVolume = VolumeStatusScript + @"
  $null = [Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $null = [Windows.Management.Deployment.PackageVolume, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $pm = New-Object Windows.Management.Deployment.PackageManager
  $vol = $null
  $volPath = [string]$env:PEL_BEDROCK_VOLUME
  if ($volPath) {
    $state = ''
    foreach ($candidate in $pm.FindPackageVolumes()) {
      if (![string]::Equals([string]$candidate.PackageStorePath, $volPath, [StringComparison]::OrdinalIgnoreCase)) { continue }
      $state = Get-VolumeState $candidate
      if ($state -eq 'VOL') { $vol = $candidate; break }
    }
    if (!$vol -and $state) { Emit ('ERROR VOLUME_' + $state); exit 6 }
    if (-not $vol) { Emit ('ERROR 0x80070002 package volume not found: ' + $volPath); exit 6 }
  }
";

        private const string PackageUriScript = @"
  $fullPath = [IO.Path]::GetFullPath($path)
  $uri = [Uri]::new(([Uri]::new($fullPath)).AbsoluteUri, [UriKind]::Absolute)
  # Treat names as filesystem components, not pre-escaped URI fragments.
  if ($uri.LocalPath -cne $fullPath -and $fullPath.Contains('%')) {
    $parts = $fullPath.TrimStart('\').Split('\')
    $prefix = if ($fullPath.StartsWith('\\')) { 'file://' } else { 'file:///' }
    for ($i=1; $i -lt $parts.Length; $i++) { $parts[$i] = [Uri]::EscapeDataString($parts[$i]) }
    $uri = [Uri]::new($prefix + ($parts -join '/'), [UriKind]::Absolute)
  }
  if (!$uri.IsFile -or ![string]::Equals($uri.LocalPath, $fullPath, [StringComparison]::OrdinalIgnoreCase)) {
    Emit 'ERROR 0x80073CF0 package file URI mismatch'; exit 3
  }
";

        private const string InstallScript = DeploymentSetup + DeploymentVolume + @"
  $path = $env:PEL_BEDROCK_PACKAGE
  if (-not $path -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { Emit 'ERROR 0x80070002 package file not found'; exit 3 }
" + PackageUriScript + @"
  if ($stop.WaitOne(0)) { Emit 'CANCELLED'; exit 0 }
  if ($vol) { $op = $pm.AddPackageAsync($uri, $null, [Windows.Management.Deployment.DeploymentOptions]::None, $vol) }
  else { $op = $pm.AddPackageAsync($uri, $null, [Windows.Management.Deployment.DeploymentOptions]::None) }
" + DeploymentWait;

        private const string MoveScript = DeploymentSetup + DeploymentVolume + @"
  $pkg = Get-AppxPackage -Name Microsoft.MinecraftUWP | Select-Object -First 1
  if (-not $pkg) { Emit 'ERROR 0x80070002 installed package not found'; exit 3 }
  if ($stop.WaitOne(0)) { Emit 'CANCELLED'; exit 0 }
  $op = $pm.MovePackageToVolumeAsync([string]$pkg.PackageFullName, [Windows.Management.Deployment.DeploymentOptions]::None, $vol)
" + DeploymentWait;

        private const string DeploymentWait = @"
  $task=$closed.Invoke($null,[object[]]@($op,$cts.Token,$sink))
  Emit 'START'
  $item=[Activator]::CreateInstance($dp)
  $last=0
  while (-not $task.IsCompleted) {
    while ($q.TryDequeue([ref]$item)) {
      $pct = [int]$item.percentage
      if ($pct -gt $last -and $pct -le 100) { $last=$pct; Emit ('PROGRESS ' + $pct) }
    }
    if ($cts.IsCancellationRequested) { Start-Sleep -Milliseconds 200 }
    elseif ($stop.WaitOne(250)) { $cts.Cancel() }
  }
  if ($task.IsCanceled) { Emit 'CANCELLED'; exit 0 }
  # AsTask throws the outer HRESULT on failure. The original WinRT operation
  # can still supply a DeploymentResult with an inner code, text and ActivityId.
  $failure=$null
  $result=$null
  if ($task.IsFaulted) {
    $failure=$task.Exception.GetBaseException()
    try { $result=$op.GetResults() }
    catch {
      try { $result=$closed.GetParameters()[0].ParameterType.GetMethod('GetResults').Invoke($op,$null) } catch { }
    }
  } else {
    $result=$task.GetAwaiter().GetResult()
  }
  $extended=$result.ExtendedErrorCode
  if ($extended -is [Exception]) { $extended=$extended.HResult }
  if ($failure -or $extended) {
    $code=if ($failure) { $failure.HResult } else { $extended }
    $line='ERROR 0x{0:X8}' -f $code
    if ($extended -and $extended -ne $code) { $line+=(' / 0x{0:X8}' -f $extended) }
    if ($result.ActivityId -and $result.ActivityId -ne [guid]::Empty) { $line+=' ActivityId='+$result.ActivityId }
    $detail=[string]$result.ErrorText
    if (!$detail -and $failure) { $detail=$failure.Message }
    Emit ($line+' '+($detail -replace '[\r\n]+', ' '))
    exit 1
  }
  Emit 'DONE'
  exit 0
}
catch {
  $e=$_.Exception
  while ($e.InnerException -and ($e -is [AggregateException] -or $e -is [Management.Automation.MethodInvocationException] -or $e -is [Reflection.TargetInvocationException])) { $e=$e.InnerException }
  Emit ('ERROR 0x{0:X8} {1}' -f $e.HResult, ($e.Message -replace '[\r\n]+', ' '))
  exit 1
}
finally {
  if ($cts) { $cts.Dispose() }
  if ($stop) { $stop.Dispose() }
}
";
    }
}
