using System;
using System.Reflection;
namespace Pel
{
    internal static class StartupTrace
    {
        private static readonly uint Started = StartTick();
        internal static string Build { get { return Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8); } }
        private static uint StartTick() { uint tick; return uint.TryParse(Environment.GetEnvironmentVariable("PEL_START_TICK"), out tick) ? tick : unchecked((uint)Environment.TickCount); }
        private static readonly string Session = Guid.NewGuid().ToString("N").Substring(0, 8);
        internal static string Format(string stage)
        {
            return "session=" + Session + " " + unchecked((uint)Environment.TickCount - Started) + "ms " + stage;
        }
        internal static void Mark(string stage)
        {
            LogPaths.Append("启动 " + Build, Format(stage));
        }
    }
}
