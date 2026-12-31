using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Pel
{
    internal sealed class GameCrashAnalysis
    {
        public string Category;
        public string Reason;
        public string Advice;
        public string Evidence;
        internal string ArtifactEvidence;
        internal Dictionary<string, string[]> Missing = new Dictionary<string, string[]>();

        public string Report()
        {
            return "【崩溃分析：" + Category + "】\r\n" + Reason
                + "\r\n建议：" + Advice
                + (string.IsNullOrEmpty(Evidence) ? "" : "\r\n日志依据：\r\n" + Evidence)
                + "\r\n\r\n—— 原始错误日志 ——\r\n";
        }

        // Only read the current launch's own log. Never diagnose an old crash-report
        // or latest.log belonging to a different run. Bound both IO and regex input.
        public static GameCrashAnalysis FromLog(string path, IEnumerable<string> tail, string gameDir = null,
            long startedAt = 0, int pid = 0, int? exitCode = null)
        {
            string text = GameCrashArtifacts.ReadLog(path, 192 * 1024, 512 * 1024);
            if (tail != null)
                text += "\n" + string.Join("\n", tail.Take(200).Select(line => line == null ? "" : ClassifiedLine(line)));
            string artifacts = GameCrashArtifacts.ReadRelated(text, gameDir, startedAt, pid);
            var result = AnalyzeInternal(text + artifacts, exitCode);
            try { result.Missing = MissingRequirements(text + artifacts); }
            catch (RegexMatchTimeoutException) { /* Still show the crash report without an installation suggestion. */ }
            if (!string.IsNullOrEmpty(artifacts))
                result.ArtifactEvidence = string.Join("\r\n", artifacts.Split(new[] { "\n--- 本次 " }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(section => "--- 本次 " + string.Join("\r\n", section.Trim().Split('\n').Take(45).Select(ClassifiedLine))));
            return result;
        }

        private static GameCrashAnalysis Result(string category, string reason, string advice, string evidence)
        {
            return new GameCrashAnalysis { Category = category, Reason = reason, Advice = advice, Evidence = evidence };
        }

        private static bool Has(string text, string value)
        {
            return text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Match(string text, string pattern)
        {
            return Regex.Match(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150)).Value;
        }

        private static string Context(string[] lines, string marker, int after)
        {
            int index = Array.FindLastIndex(lines, line => Has(line, marker));
            if (index < 0) return "";
            return string.Join("\r\n", lines.Skip(index).Take(after + 1).Select(line =>
                line.Length > 700 ? line.Substring(0, 700) + "…" : line));
        }

        private static string ShortEvidence(string evidence)
        {
            string value = evidence.Trim();
            return value.Length > 180 ? value.Substring(0, 180) + "…" : value;
        }

        private static string ModNames(string evidence)
        {
            var names = Regex.Matches(evidence, @"\bMod\s+['""]([^'""\r\n]+)['""]", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150))
                .Cast<System.Text.RegularExpressions.Match>().Select(match => match.Groups[1].Value)
                .Where(name => name.Length <= 60).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            return names.Length == 0 ? "" : "涉及模组：" + string.Join("、", names) + "。";
        }

        private static string Group(string line, string pattern, string name)
        {
            try
            {
                if (line == null || line.Length > 4096) return "";
                return Regex.Match(line, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))
                    .Groups[name].Value.Trim();
            }
            catch { return ""; }
        }

        private static bool IsDependencyRequirement(string line)
        {
            return (Has(line, "需要") && Has(line, "但没有安装它")) ||
                Match(line, @"\b(?:requires?|depends\s+on|needs?)\b").Length != 0;
        }

        private static bool IsResolverSolution(string line)
        {
            return Match(line, @"(?:^|\s)[-*]\s*(?:install|add|upgrade|update|replace|remove|卸载|安装|更新|替换)\b").Length != 0;
        }

        private static string[] DependencyEvidence(string[] lines)
        {
            var evidence = new List<string>();
            bool inMissingSection = false;
            int missingSectionLines = 0;
            foreach (string raw in lines)
            {
                string line = raw ?? "";
                if (Has(line, "Missing or unsupported mandatory dependencies") ||
                    Has(line, "Missing mandatory dependencies") || Has(line, "未找到或不支持的必需依赖"))
                {
                    inMissingSection = true;
                    missingSectionLines = 0;
                    evidence.Add(ClassifiedLine(line));
                    continue;
                }
                if (inMissingSection)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        if (missingSectionLines > 0) inMissingSection = false;
                        continue;
                    }
                    // Keep the loader's dependency rows and their version fields, but stop before
                    // unrelated timestamped log output.
                    if (line[0] == ' ' || line[0] == '\t' ||
                        Has(line, "Mod ID:") || Has(line, "Requested by:") ||
                        Has(line, "Expected range:") || Has(line, "Actual version:"))
                    {
                        evidence.Add(ClassifiedLine(line.Trim()));
                        if (++missingSectionLines >= 18) inMissingSection = false;
                        continue;
                    }
                    inMissingSection = false;
                }

                if (IsDependencyRequirement(line) || IsResolverSolution(line) ||
                    Has(line, "A potential solution has been determined") ||
                    Has(line, "确定了一种可能的解决方法"))
                    evidence.Add(ClassifiedLine(line.Trim()));
            }
            return evidence.Where(line => !string.IsNullOrWhiteSpace(line))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        }

        private static string[] DependencySummaries(IEnumerable<string> evidence)
        {
            var result = new List<string>();
            foreach (string line in evidence ?? Enumerable.Empty<string>())
            {
                string id = Group(line, @"\bMod\s+ID\s*:\s*['""](?<id>[A-Za-z0-9_.-]+)['""]", "id");
                if (id.Length > 0)
                {
                    string requester = Group(line, @"\bRequested\s+by\s*:\s*['""](?<id>[^'""]+)['""]", "id");
                    string expected = Group(line, @"\bExpected\s+range\s*:\s*['""](?<value>[^'""]+)['""]", "value");
                    string actual = Group(line, @"\bActual\s+version\s*:\s*['""](?<value>[^'""]+)['""]", "value");
                    string detail = id;
                    if (requester.Length > 0) detail += "（由 " + requester + " 依赖";
                    else if (expected.Length > 0 || actual.Length > 0) detail += "（";
                    if (expected.Length > 0) detail += (detail.EndsWith("（", StringComparison.Ordinal) ? "" : "；") + "要求 " + expected;
                    if (actual.Length > 0) detail += (detail.EndsWith("（", StringComparison.Ordinal) ? "" : "；") + "当前 " + actual;
                    if (detail.EndsWith("（", StringComparison.Ordinal)) detail = detail.Substring(0, detail.Length - 1);
                    else if (detail.Contains("（")) detail += "）";
                    result.Add(detail);
                    continue;
                }

                id = Group(line, @"\b(?:of|for)\s+(?<id>[A-Za-z0-9_.-]+)\s*,?\s*which\s+is\s+(?:missing|not\s+installed|unavailable|unsupported|incompatible)\b", "id");
                if (id.Length > 0)
                {
                    string requirement = Group(line, @"\b(?:requires?|depends\s+on|needs?)\s+(?<value>.+?)\s+of\s+" + Regex.Escape(id) + @"\b", "value");
                    result.Add(id + (requirement.Length > 0 ? "（要求 " + requirement + "；当前缺失或不兼容）" : "（当前缺失或不兼容）"));
                    continue;
                }

                if (Has(line, "需要") && Has(line, "但没有安装它"))
                {
                    var detail = Regex.Match(line, @"模组\s+['""](?<name>[^'""\r\n]{1,80})['""][^\r\n]{0,120}?" + ChineseMissing);
                    if (!detail.Success) result.Add(line.TrimStart(' ', '-', '*').TrimEnd('！', '。'));
                    else
                    {
                        string range = FabricChineseRange(detail.Groups["range"].Value);
                        result.Add(detail.Groups["name"].Value + " 缺少 " + detail.Groups["id"].Value
                            + (range == "*" ? "" : " " + range));
                    }
                    continue;
                }

                if (IsResolverSolution(line))
                {
                    string suggestion = Regex.Replace(line, @"^.*?[-*]\s*", "").Trim();
                    if (suggestion.Length > 0) result.Add("加载器建议：" + suggestion);
                }
            }
            // Keep installation advice in the evidence, without repeating the same missing mod in the summary.
            if (result.Any(item => !item.StartsWith("加载器建议：", StringComparison.Ordinal)))
                result.RemoveAll(item => item.StartsWith("加载器建议：", StringComparison.Ordinal));
            return result.Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        }

        private static GameCrashAnalysis AnalyzeDependencies(string[] lines, string text)
        {
            bool explicitMissing = Has(text, "Missing or unsupported mandatory dependencies") ||
                Has(text, "Missing mandatory dependencies") || Has(text, "未找到或不支持的必需依赖");
            bool resolverFailed = Has(text, "Incompatible mods found!") || Has(text, "Mod resolution failed") ||
                Has(text, "ModResolutionException") || Has(text, "ModLoadingException") ||
                Has(text, "A potential solution has been determined") || Has(text, "确定了一种可能的解决方法");
            string[] evidenceLines = DependencyEvidence(lines);
            bool hasRequirements = evidenceLines.Any(IsDependencyRequirement);
            bool hasSolutions = evidenceLines.Any(IsResolverSolution);
            if (!explicitMissing && !(resolverFailed && (hasRequirements || hasSolutions))) return null;

            var summaries = DependencySummaries(evidenceLines);
            string issue = summaries.Length > 0
                ? "这些模组或组件还没装，或者版本不对：" + string.Join("、", summaries) + "。"
                : "有模组缺少运行所需的组件，或者组件版本不对。";
            string advice = hasSolutions
                ? "按下方建议安装、更新或替换模组。要选支持当前游戏和加载器的版本，不一定是最新版。"
                : "按日志中的名称（Mod ID）和版本要求，装好缺少的模组或换成合适的版本。注意核对游戏和加载器版本。";
            string evidence = string.Join("\r\n", evidenceLines);
            return Result("缺少前置或版本不匹配", issue, advice, evidence);
        }

        private const string ChineseMissing = @"需要\s+(?<id>[a-z][a-z0-9_-]{1,63})\s+的\s+(?<range>[^\r\n]{1,160}?)[，,]\s*但没有安装它";

        private static string FabricChineseRange(string value)
        {
            string range = value.Trim();
            if (range == "任意版本") return "*";
            var match = Regex.Match(range, @"^(?:任意\s+)?(\S+?)\s*(及以上|及以下|以上任意|以下任意)?版本$");
            if (match.Success)
            {
                string v = match.Groups[1].Value;
                switch (match.Groups[2].Value)
                {
                    case "及以上": return ">=" + v;
                    case "及以下": return "<=" + v;
                    case "以上任意": return ">" + v;
                    case "以下任意": return "<" + v;
                    default: return v;
                }
            }
            match = Regex.Match(range, @"^从\s+(\S+?)（(不?含)）到\s+(\S+?)（(不?含)）的任意版本$");
            if (!match.Success) return range;
            return (match.Groups[2].Value == "含" ? ">=" : ">") + match.Groups[1].Value
                + (match.Groups[4].Value == "含" ? " <=" : " <") + match.Groups[3].Value;
        }

        // Only explicit missing entries, never "wrong version", optional suggestions or runtime components.
        internal static Dictionary<string, string[]> MissingRequirements(string input)
        {
            var found = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            void Add(string id, string range)
            {
                id = id.ToLowerInvariant();
                if (id == "fabricapi" || id == "fabric_api") id = "fabric-api";
                if (new[] { "minecraft", "java", "fabricloader", "forge", "neoforge", "quilt_loader" }.Contains(id)) return;
                if (!found.TryGetValue(id, out var ranges))
                {
                    if (found.Count >= 16) return;
                    found[id] = ranges = new HashSet<string>();
                }
                if (!string.IsNullOrWhiteSpace(range)) ranges.Add(range.Trim());
            }
            const string fabric = @"(?i)\b(?:requires?|depends on|needs?)\s+(?<range>[^\r\n]{1,160}?)\s+of\s+(?<id>[a-z][a-z0-9_-]{1,63})\s*,?\s*which is (?:missing|not installed)\b";
            const string forge = @"(?i)\bMod ID\s*:\s*['""](?<id>[a-z][a-z0-9_-]{1,63})['""]\s*,?\s*(?:Requested by\s*:\s*['""][^'""\r\n]+['""]\s*,?\s*)?(?:Expected range\s*:\s*['""](?<range>[^'""\r\n]+)['""]\s*,?\s*)?Actual version\s*:\s*['""]\[?MISSING\]?['""]";
            foreach (var pattern in new[] { fabric, forge })
                foreach (Match m in Regex.Matches(input ?? "", pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                    Add(m.Groups["id"].Value, m.Groups["range"].Value);
            foreach (Match m in Regex.Matches(input ?? "", ChineseMissing, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                Add(m.Groups["id"].Value, FabricChineseRange(m.Groups["range"].Value));
            // Locale-independent Fabric diagnostic, only when no localized detail was available for this ID.
            const string hardMissing = @"\bHARD_DEP_NO_CANDIDATE\s+[^\r\n{]{1,160}\{depends (?<id>[a-z][a-z0-9_-]{1,63}) @ \[(?<range>[^\]\r\n]{1,160})\]\}";
            foreach (Match m in Regex.Matches(input ?? "", hardMissing, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                if (!found.ContainsKey(m.Groups["id"].Value)) Add(m.Groups["id"].Value, m.Groups["range"].Value);
            return found.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
        }

        public static GameCrashAnalysis Analyze(string input) => AnalyzeInternal(input, null);

        private static GameCrashAnalysis AnalyzeInternal(string input, int? exitCode)
        {
            try { return AnalyzeCore(input ?? "", exitCode); }
            catch { return Unknown(exitCode); }
        }

        private static string ClassifiedLine(string value)
        {
            return value.Length > 700 ? value.Substring(0, 700) + "…" : value;
        }

        private static string RootCause(string[] lines)
        {
            return lines.Reverse().FirstOrDefault(line => Has(line, "Caused by:") &&
                Match(line, @"\b(?:[\w$]+\.)+[\w$]+(?:Error|Exception)\b").Length != 0) ?? "";
        }

        private static GameCrashAnalysis AnalyzeNative(string text, string[] lines)
        {
            if (!Has(text, "A fatal error has been detected by the Java Runtime Environment")) return null;
            string signal = lines.LastOrDefault(line => Match(line, @"\b(?:EXCEPTION_[A-Z_]+|SIG(?:SEGV|BUS|ILL|ABRT))\b").Length != 0) ?? "";
            string frame = Context(lines, "Problematic frame:", 2);
            if (string.IsNullOrEmpty(signal) && string.IsNullOrEmpty(frame)) return null;
            string evidence = ClassifiedLine(signal) + (frame.Length != 0 ? "\r\n" + frame : "");
            if (Match(frame, @"\b(?:nvoglv\w*|atio\w*|amdog\w*|ig\w*icd\w*|ig\w*dx\w*)\.dll\b").Length != 0)
                return Result("显卡驱动原生崩溃", "游戏在使用显卡驱动时崩溃了，但不一定是驱动本身出了问题。",
                    "从显卡官网下载并更新驱动。如果是更新后才出错，试试换回之前的版本。也可以关闭游戏内悬浮窗，用相同版本的原版游戏试试。", evidence.Trim());
            return Result("Java / 原生组件崩溃", "Java 或它调用的系统组件崩溃了。",
                "请保留这次的崩溃日志（hs_err_pid 开头），查看出错的是 Java、驱动还是模组用到的组件。不要只看退出码就删除模组。", evidence.Trim());
        }

        private static GameCrashAnalysis AnalyzeRootCause(string line, string wrapper)
        {
            string proof = (wrapper.Length > 0 ? ClassifiedLine(wrapper) + "\r\n" : "") + ClassifiedLine(line);
            if (Match(line, @"\b(?:ParsingException|JsonSyntaxException|JsonParseException|MalformedJsonException|TomlParseException)\b").Length > 0
                || Has(line, "Failed loading config file"))
                return Result("配置或 JSON 数据解析失败", "游戏读不懂某个文件的内容，可能是模组配置、资源文件或存档。",
                    "先备份，再按日志里的路径找到出错的文件。确认是配置文件后，只重建那一个。不要删除整个 config 文件夹或存档。", proof);
            if (Match(line, @"\b(?:AccessDeniedException|UnauthorizedAccessException)\b|Permission denied|Access is denied").Length > 0)
                return Result("文件访问被拒绝", "游戏或加载器打不开需要的文件。",
                    "按日志里的路径找到文件，关闭正在使用它的程序，再检查文件夹的读写权限和安全软件的拦截记录。", proof);
            if (Match(line, @"No space left on device|There is not enough space on the disk|磁盘空间不足").Length > 0)
                return Result("磁盘空间不足", "磁盘空间不够，游戏没法写入文件。",
                    "检查游戏和系统临时文件分别在哪个盘，给空间不足的盘腾出空间后再试。", proof);
            if (Has(line, "UnsatisfiedLinkError"))
                return Result("原生运行库加载失败", "Java 找不到或打不开游戏需要的组件（例如 DLL 文件）。",
                    "按日志里的文件名检查对应组件是否装好、位数是否和 Java 一致。不要随意下载同名 DLL 覆盖原文件。", proof);
            if (Match(line, @"\b(?:ZipException|InvalidJarException)\b").Length > 0)
                return Result("JAR 或压缩文件无法读取", "这个压缩文件可能没下完、已损坏或格式不对。",
                    "在下方日志里找到出错的文件名，重新下载这个文件即可。不要清空整个游戏文件夹。", proof);
            if (Has(line, "NoClassDefFoundError") || Has(line, "ClassNotFoundException") ||
                Match(line, @"\b(?:NoSuchMethodError|NoSuchFieldError|AbstractMethodError|IncompatibleClassChangeError)\b").Length > 0)
                return Result("类或接口不匹配", "游戏找不到需要的功能。可能少装了模组，也可能是模组或游戏组件的版本不对。",
                    "按下方日志检查相关模组、它需要的其他模组和加载器的版本。如果出错的是游戏本身，也要检查游戏文件是否完整。", proof);
            if (Match(line, @"\b(?:InvalidInjectionException|InjectionError|MixinApplyError|MixinTransformerError|InvalidMixinException)\b").Length > 0)
                return Result("模组注入失败", "模组没能按预期修改游戏功能（Mixin）。日志里提到的模组不一定是唯一原因。",
                    "检查该模组是否支持当前游戏和加载器。可以先复制一份游戏，在副本里停用相关模组再试。", proof);
            return null;
        }

        private static GameCrashAnalysis Unknown(int? exitCode = null, string[] lines = null)
        {
            string evidence = lines == null ? "" : RootCause(lines);
            if (evidence.Length == 0 && lines != null)
                evidence = lines.Reverse().FirstOrDefault(line =>
                    Has(line, "Exception in thread") || Has(line, "/FATAL]") || Has(line, "---- Minecraft Crash Report ----")) ?? "";
            if (exitCode.HasValue && exitCode.Value < 0)
            {
                uint code = unchecked((uint)exitCode.Value);
                string status = code == 0xC0000005u ? "访问冲突" : code == 0xC0000135u ? "启动时缺少 DLL"
                    : code == 0xC000007Bu ? "可执行文件或 DLL 格式无效" : "";
                if (code == 0xC0000409u)
                    return Result("Windows Fail-Fast 退出（0xC0000409）",
                        "Windows 强制关闭了游戏。只看退出码无法确定原因，不能断定是内存写入越界或模组冲突。",
                        "先保留这次的 Java 日志。在 Windows 搜索「查看可靠性历史记录」或「事件查看器」，找到这次出错的程序和组件，再检查 Java、相关 DLL、显卡驱动和额外的 Java 启动参数。",
                        "Windows 退出状态：0xC0000409（Fail-Fast）；该状态不包含足以单独归因的故障模块或子码。");
                if (status.Length > 0)
                    return Result("Windows 原生退出：" + status, "退出码只说明出了哪类错，不能确定是哪个模组或组件导致的。",
                        "请保留这次 Java 的崩溃报告，或在 Windows「事件查看器」中找到这次错误，记下出错的组件名。",
                        "Windows 退出状态：0x" + code.ToString("X8") + (evidence.Length != 0 ? "\r\n" + ClassifiedLine(evidence) : ""));
            }
            if (evidence.Length == 0 && lines != null && !lines.Any(line => !string.IsNullOrWhiteSpace(line)))
                return Result("没有捕获到游戏输出", "游戏意外退出，没有留下可供分析的运行日志。",
                    "请再启动一次。如果还是没有日志，反馈时请附上退出码和能找到的本次 Java 或 Minecraft 崩溃报告。", "");
            return Result(evidence.Length == 0 ? "原因未确定" : "捕获到异常，但根因未确定",
                evidence.Length == 0 ? "日志没有说明游戏为什么退出。只看退出码不能断定是模组冲突。" : "游戏退出前出现了下方错误，但还不能确定是哪个模组或组件导致的。",
                "反馈时请复制完整错误报告。如果游戏文件夹里有本次生成的崩溃日志（在 crash-reports 文件夹中或文件名以 hs_err_pid 开头），请一起附上。",
                ClassifiedLine(evidence));
        }

        private static GameCrashAnalysis AnalyzeCore(string input, int? exitCode)
        {
            if (input.Length > 1200000) input = input.Substring(0, 600000) + "\n" + input.Substring(input.Length - 600000);
            // A malformed log entry can span megabytes. Keep all normal lines and bound each regex input line.
            var lines = input.Replace("\r", "").Split('\n').Select(line =>
                line.Length <= 4096 ? line : line.Substring(0, 3072) + " … " + line.Substring(line.Length - 1024)).ToArray();
            // Ignore launch commands / launcher comments: user names, paths and
            // command-line arguments are not exception evidence.
            if (!exitCode.HasValue)
            {
                string footer = lines.LastOrDefault(line => line.StartsWith("# 退出码 ", StringComparison.Ordinal));
                if (footer != null && int.TryParse(footer.Substring("# 退出码 ".Length).Trim(), out var parsed)) exitCode = parsed;
            }
            string text = string.Join("\n", lines.Where(line => !line.StartsWith("#") ||
                (line.StartsWith("# ", StringComparison.Ordinal) &&
                    (Has(line, "Java Runtime Environment") || Has(line, "Problematic frame") ||
                    Has(line, "EXCEPTION_") || Has(line, "SIGSEGV") || Has(line, "SIGBUS") ||
                    Has(line, "SIGILL") || Has(line, "SIGABRT") || Has(line, "Native memory allocation") ||
                    Match(line, @"^#\s+[CVJjv]\s+\[").Length > 0))));
            lines = text.Split('\n');

            string missingJarProvider = lines.LastOrDefault(line => Has(line, "ProviderNotFoundException")
                && Has(line, "Provider \"jar\" not found"));
            if (missingJarProvider != null)
                return Result("Java 运行时缺少 JAR 文件系统模块",
                    "Fabric 打不开游戏文件（JAR）。当前 Java 可能缺少读取这类文件的组件（jdk.zipfs）。",
                    "在「版本设置」里换成符合游戏要求的完整版 Java，没装的话先安装。这个错误不代表模组冲突，不用先删模组。",
                    ClassifiedLine(missingJarProvider.Trim()));

            if (Has(text, "DuplicateModsFoundException") || Has(text, "Duplicate versions for mod ID") || Has(text, "Found duplicate mods"))
                return Result("模组重复安装", "同一个模组装了不止一次，可能还装了不同版本。",
                    "按下方文件名或模组名称（Mod ID）检查 mods 文件夹。每个模组只保留一个支持当前游戏和加载器的版本。",
                    Context(lines, Has(text, "Found duplicate mods") ? "Found duplicate mods" : Has(text, "Duplicate versions for mod ID") ? "Duplicate versions for mod ID" : "DuplicateModsFoundException", 8));

            var dependencyDiagnosis = AnalyzeDependencies(lines, text);
            if (dependencyDiagnosis != null) return dependencyDiagnosis;

            string conflict = Match(text, @"(?m)^.*\bMod\s+['""].+?\bis incompatible with\b[^\n]+$");
            if (conflict.Length > 0 && (Has(text, "Incompatible mods found!") || Has(text, "ModResolutionException") || Has(text, "ModLoadingException")))
                return Result("模组不兼容", ModNames(conflict) + "这些模组不能一起使用。",
                    "按下方提示移除其中一个模组，或选择彼此兼容的版本。", conflict.Trim());

            string dependency = Match(text, @"(?m)^.*\bMod\s+['""].+?\brequires\b[^\n]+$");
            if (Has(text, "Incompatible mods found!") && dependency.Length > 0)
                return Result("缺少前置或版本不匹配", ModNames(dependency) + "少装了模组需要的组件，或者游戏、加载器、组件的版本不对。",
                    "按下方名称和版本要求安装缺少的模组，或换成支持当前游戏和加载器的版本，不一定要用最新版。",
                    Context(lines, "More details:", 9).Length > 0 ? Context(lines, "More details:", 9) : dependency);

            if (Has(text, "Missing or unsupported mandatory dependencies") || Has(text, "Missing mandatory dependencies"))
            {
                string marker = Has(text, "Missing or unsupported mandatory dependencies")
                    ? "Missing or unsupported mandatory dependencies" : "Missing mandatory dependencies";
                return Result("缺少前置或版本不匹配", "Forge / NeoForge 发现有模组需要的组件没装，或者版本不对。",
                    "对照下方模组名称（Mod ID）、要求的版本和已装的版本，补装缺少的模组或换成合适的版本。", Context(lines, marker, 8));
            }
            string forgeDependency = Match(text, @"(?m)^.*\bMod\s+\S+\s+requires\s+[^\n]+$");
            if (Has(text, "ModLoadingException") && forgeDependency.Length > 0)
                return Result("缺少前置或版本不匹配", "模组没能加载。下方列出了它需要的其他模组或游戏版本。",
                    "按日志里的版本要求补装缺少的模组，或换成支持当前游戏的版本。", forgeDependency);

            if (Has(text, "Incompatible mods found!"))
                return Result("模组或加载器版本不兼容", "Fabric / Quilt 无法加载这组模组，可能是版本不对或少装了某个模组。",
                    "按下方提示替换、安装或移除模组。这不一定是两个模组互相冲突。", Context(lines, "Incompatible mods found!", 12));

            if (Has(text, "java.lang.UnsupportedClassVersionError") || Has(text, "Unsupported major.minor version"))
                return Result("Java 版本过低", "当前 Java 版本太旧，无法运行这个游戏或模组。",
                    "在「版本设置」里选择符合游戏、加载器和模组要求的 Java，再启动游戏。", Context(lines,
                        Has(text, "java.lang.UnsupportedClassVersionError") ? "java.lang.UnsupportedClassVersionError" : "Unsupported major.minor version", 2));

            if (Has(text, "java.lang.IllegalAccessError") && Has(text, "does not export"))
                return Result("Java 模块访问不兼容", "Java 不允许程序使用某些内部功能，可能是 Java 版本与加载器或模组不兼容。",
                    "换用游戏和加载器支持的 Java 版本。不要盲目升级 Java 或添加绕过检查的启动参数。", Context(lines, "java.lang.IllegalAccessError", 2));

            if (Has(text, "Could not reserve enough space") || Has(text, "Native memory allocation (malloc) failed") || Has(text, "There is insufficient memory for the Java Runtime Environment"))
                return Result("系统内存不足", "电脑暂时分不出足够的内存来启动游戏。",
                    "先关掉占内存较多的程序，检查电脑的可用内存和虚拟内存。如果给游戏分配得太多，请调低「内存分配」，并确认使用的是 64 位 Java。",
                    Context(lines, Has(text, "Could not reserve enough space") ? "Could not reserve enough space" : Has(text, "Native memory allocation (malloc) failed") ? "Native memory allocation (malloc) failed" : "There is insufficient memory for the Java Runtime Environment", 2));

            if (Has(text, "java.lang.OutOfMemoryError:"))
                return Result("Java 内存不足", "游戏运行时用光了 Java 可用的内存。",
                    "如果电脑还有空闲内存，可以在「版本设置」里适当调高「内存分配」，尤其是玩整合包时。如果内存占用一直上涨，请检查最近安装的模组。", Context(lines, "java.lang.OutOfMemoryError:", 2));

            if (Has(text, "GLFW error 65542") || Has(text, "GLFW error 65543") || Has(text, "Pixel format not accelerated"))
                return Result("显卡 / OpenGL 初始化失败", "游戏没能启用显卡提供的绘图功能。",
                    "确认显卡支持这版游戏要求的 OpenGL，并从显卡官网安装驱动。如果正在用远程桌面，请直接在这台电脑上试一次。", Context(lines,
                        Has(text, "Pixel format not accelerated") ? "Pixel format not accelerated" : Has(text, "GLFW error 65542") ? "GLFW error 65542" : "GLFW error 65543", 2));

            if (Has(text, "Cannot find launch target"))
                return Result("加载器启动组件缺失或未加载", "加载器找不到启动游戏需要的组件。",
                    "检查加载器和游戏文件是否装完整。仍然失败时，请附上完整日志反馈。这个错误不代表模组冲突。", Context(lines, "Cannot find launch target", 2));

            var native = AnalyzeNative(text, lines);
            if (native != null) return native;

            var recentLines = lines.Skip(Math.Max(0, lines.Length - 320)).ToArray();
            // The Java launcher localizes "Caused by" and its output can arrive
            // with the wrong encoding. Match the stable exception and entrypoint.
            string fabricMainMissing = recentLines.LastOrDefault(line =>
                Match(line, @"\b(?:ClassNotFoundException|NoClassDefFoundError)\s*:\s*net[./]fabricmc[./]loader[./](?:impl[./])?launch[./]knot[./]KnotClient\b").Length != 0);
            if (fabricMainMissing != null)
                return Result("Fabric Loader 启动入口缺失",
                    "Java 没能加载 Fabric 启动游戏所需的组件（KnotClient），还没开始正常加载模组。",
                    "先用新版 PEL 再启动一次，让它检查并补齐启动文件。如果仍然失败，请保留完整启动日志，检查 Fabric Loader 文件是否齐全、版本和游戏配置是否匹配。不要先删模组、配置或存档。",
                    ClassifiedLine(fabricMainMissing.Trim()));
            int reportStart = Array.FindLastIndex(lines, line => line.Trim() == "---- Minecraft Crash Report ----");
            var reportLines = reportStart < 0 ? new string[0] : lines.Skip(reportStart + 1).Take(180)
                .TakeWhile(line => !Has(line, "A detailed walkthrough") && !Has(line, "--- 本次 JVM")).ToArray();
            string root = RootCause(reportLines);
            if (root.Length == 0) root = RootCause(recentLines);
            string entrypoint = Match(text, @"(?m)^.*Could not execute entrypoint stage [^\n]*provided by ['""][^\n]+$");
            string injection = Match(text, @"(?m)^.*(?:Mixin apply for mod\s+\S+\s+failed|from mod\s+\S+\s+from phase[^\n]*FAILED)[^\n]*$");
            string wrapper = entrypoint.Length > 0 ? entrypoint : injection;
            string detail = root.Length > 0 ? root : (reportLines.FirstOrDefault(line =>
                Match(line.TrimStart(), @"^(?:[\w$]+\.)+[\w$]+(?:Exception|Error)(?:\s*:|\s*$)").Length != 0)
                ?? recentLines.LastOrDefault(line => Has(line, "Exception in thread") || Has(line, "Failed loading config file")) ?? "");
            if (detail.Length > 0)
            {
                var diagnosis = AnalyzeRootCause(detail, wrapper);
                if (diagnosis != null) return diagnosis;
            }

            string mixin = injection;
            if (mixin.Length > 0)
                return Result("模组注入失败（可能存在兼容问题）", "模组没能按预期修改游戏功能：" + ShortEvidence(mixin),
                    "先在游戏副本中停用下方提到的模组再试。检查它是否支持当前游戏和加载器、需要的其他模组是否都装好了。", ClassifiedLine(mixin) + (root.Length > 0 ? "\r\n" + ClassifiedLine(root) : ""));

            string modFailure = entrypoint;
            if (modFailure.Length > 0)
                return Result("模组初始化失败", "模组没能正常启动：" + ShortEvidence(modFailure),
                    "检查该模组和它需要的其他模组的版本。下方日志中「Caused by」后面有更多线索，暂时不能断定是模组冲突。", ClassifiedLine(modFailure) + (root.Length > 0 ? "\r\n" + ClassifiedLine(root) : ""));

            if (Has(text, "Error: Could not find or load main class") || Has(text, "Error: Unable to access jarfile"))
                return Result("启动文件或启动配置异常", "Java 找不到或打不开启动游戏需要的文件。",
                    "按下方路径检查文件是否存在、能否打开，并确认游戏是否安装完整。", Context(lines,
                        Has(text, "Error: Could not find or load main class") ? "Error: Could not find or load main class" : "Error: Unable to access jarfile", 2));
            return Unknown(exitCode, recentLines);
        }
    }
}
