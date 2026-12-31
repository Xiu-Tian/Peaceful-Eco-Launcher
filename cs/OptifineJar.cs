using System.IO;
using System.Threading;

namespace Geode.Core
{
    internal static class OptifineJar
    {
        internal const long MaxBytes = 64L * 1024 * 1024;
        private const long MaxExpanded = 256L * 1024 * 1024;

        internal static void Verify(string path, CancellationToken ct)
        {
            using var input = File.OpenRead(path);
            using var reader = new BinaryReader(input);
            if (input.Length < 22 || input.Length > MaxBytes || reader.ReadUInt32() != 0x04034b50)
                throw new InvalidDataException("响应不是有效的 OptiFine JAR");
            ZipIntegrity.Verify(input, ct, MaxExpanded, "optifine/Installer.class");
        }
    }
}
