using System;
using System.Reflection;

namespace Geode.Core
{
    public static class AppInfo
    {
        public const string Name = "PEL";
        public const string ChineseName = "Peaceful Eco Launcher";
        public static string Version { get { return Pel.LauncherUpdater.CurrentVersion(); } }
        public static string BuildTag => Name + "-" + Version;
        public const string Slogan = "让每一次进入方块世界都更简单";
        public const string RepoNote = "原创实现，功能设计参考社区启动器的通用做法";
    }
}
