using System;
using System.IO;
using System.Text;

namespace Pel
{
    // Per-user completion survives a WebView profile change or EXE replacement.
    // Never infer completion from installed games or the telemetry preference.
    internal static class Onboarding
    {
        private static readonly object Gate = new object();
        private static string Marker => Path.Combine(Distribution.UserDataRoot, "onboarding.json");

        internal static bool Completed()
        {
            lock (Gate)
            {
                try
                {
                    var file = new FileInfo(Marker);
                    if (!file.Exists || file.Length > 4096) return false;
                    var data = Json.Obj(Json.Parse(File.ReadAllText(file.FullName, Encoding.UTF8)));
                    return Json.Pick(data, "completed") is bool done && done;
                }
                catch (Exception ex)
                {
                    Geode.Core.Log.Warn("读取首次引导记录失败：" + ex.GetType().Name);
                    return false;
                }
            }
        }

        internal static object Complete()
        {
            lock (Gate)
            {
                string temp = null;
                try
                {
                    if (!Completed())
                    {
                        var path = Marker;
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.WriteAllText(temp, Json.Stringify(new { completed = true, version = 2 }), new UTF8Encoding(false));
                        if (File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                    }
                    return new { completed = true };
                }
                catch (Exception ex)
                {
                    Geode.Core.Log.Warn("保存首次引导记录失败：" + ex.GetType().Name);
                    return new { completed = false };
                }
                finally
                {
                    try { if (temp != null && File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
