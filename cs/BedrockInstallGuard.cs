using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Pel
{
    // The GDK catalog label (e.g. 1.26.71.01) isn't an AppX version
    // (1.26.7101.0). Only compare the numeric, four-part package versions.
    internal sealed class BedrockInstallGuard
    {
        private readonly string id;
        private readonly Version target;
        private readonly Action<InstallProgress> report;
        private readonly CancellationToken ct;

        internal BedrockInstallGuard(string id, string packageVersion, Action<InstallProgress> report, CancellationToken ct)
        {
            this.id = id;
            this.report = report;
            this.ct = ct;
            if (!BedrockRegistration.TryVersion(packageVersion, out target))
                throw new InvalidDataException("无法确认基岩版安装包的系统版本，请刷新版本目录后重试。");
        }

        // Reused before the download and immediately before deployment.
        internal Dictionary<string, object> SkipIfInstalled(BedrockRegistration state, long bytes)
        {
            ct.ThrowIfCancellationRequested();
            if (state.Problem.Length != 0) throw new IOException(state.Problem);
            if (state.Installed.Length == 0) return null;
            var actual = Version.Parse(state.Installed);
            return actual < target ? null : Skip(state, bytes, actual > target);
        }

        private Dictionary<string, object> Skip(BedrockRegistration state, long bytes, bool newer)
        {
            ct.ThrowIfCancellationRequested();
            report?.Invoke(new InstallProgress {
                Phase = newer ? "本机版本更高，已阻止降级" : "已安装目标版本，跳过重复安装",
                Destination = state.Location, DeploymentFinalizing = true, OverallPercent = 99
            });
            return new Dictionary<string, object> {
                { "id", id }, { "bytes", bytes }, { "bedrockOutcome", newer ? "newer" : "current" }
            };
        }

        // A Store install may finish between our last check and AddPackageAsync.
        // CFB alone is never proof of success: require a new, healthy registration
        // for this user and this exact version. Do not retry or remove any package.
        internal Dictionary<string, object> Deploy(Action addPackage, Func<BedrockRegistration> recheck, long bytes)
        {
            ct.ThrowIfCancellationRequested();
            try { addPackage(); }
            catch (IOException error) when (BedrockDeploymentDiagnostics.IsAlreadyInstalled(error.Message))
            {
                ct.ThrowIfCancellationRequested();
                report?.Invoke(new InstallProgress { Phase = "核对 Windows 中已安装的基岩版" });
                BedrockRegistration state;
                try { state = recheck(); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new IOException(error.Message + " 重新查询安装状态失败：" + BedrockDeploymentDiagnostics.Clean(ex.Message), error);
                }
                ct.ThrowIfCancellationRequested();
                if (state.Problem.Length == 0 && BedrockRegistration.TryVersion(state.Installed, out var actual) && actual == target)
                    return Skip(state, bytes, false);
                var reason = state.Problem.Length > 0 ? state.Problem : state.Installed.Length == 0
                    ? "当前用户未注册基岩版。" : "当前注册版本为 " + state.Installed + "。";
                throw new IOException(error.Message + " 重新核对：目标版本为 " + target + "，" + reason, error);
            }
            return null;
        }

        internal void Confirm(BedrockRegistration state)
        {
            if (state.Problem.Length != 0) throw new IOException("系统已结束部署，但无法确认结果：" + state.Problem);
            if (!BedrockRegistration.TryVersion(state.Installed, out var actual) || actual != target)
                throw new IOException("安装结束，但系统报告的基岩版版本是 " + (state.Installed.Length == 0 ? "（未检测到）" : state.Installed)
                    + "，预期 " + target + "。部署可能没有完成，请刷新核对。");
        }
    }
}
