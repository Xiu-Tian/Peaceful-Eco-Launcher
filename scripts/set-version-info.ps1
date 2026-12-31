param(
  [Parameter(Mandatory = $true)]
  [string]$Path,
  [Parameter(Mandatory = $true)]
  [string]$ProductVersion,
  [Parameter(Mandatory = $true)]
  [UInt16]$Revision
)

$ErrorActionPreference = 'Stop'

$source = @'
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class PelVersionResource
{
    private static string productVersion;
    private static ushort major, minor, patch, revision;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr BeginUpdateResource(string fileName, bool deleteExistingResources);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateResource(IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] data, uint dataSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateResource(IntPtr update, IntPtr type, IntPtr name, ushort language, IntPtr data, uint dataSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EndUpdateResource(IntPtr update, bool discard);

    private static byte[] FixedFileInfo()
    {
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            writer.Write((uint)0xFEEF04BD);
            writer.Write((uint)0x00010000);
            writer.Write(((uint)major << 16) | minor);
            writer.Write(((uint)patch << 16) | revision);
            writer.Write(((uint)major << 16) | minor);
            writer.Write(((uint)patch << 16) | revision);
            writer.Write((uint)0x0000003F);
            writer.Write((uint)0x00000000);
            writer.Write((uint)0x00040004); // VOS_NT_WINDOWS32
            writer.Write((uint)0x00000001); // VFT_APP
            writer.Write((uint)0x00000000);
            writer.Write((uint)0x00000000);
            writer.Write((uint)0x00000000);
            return stream.ToArray();
        }
    }

    private static void Align(MemoryStream stream)
    {
        while ((stream.Position & 3) != 0) stream.WriteByte(0);
    }

    private static byte[] Block(string key, ushort valueLength, ushort type, byte[] value, byte[] children)
    {
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream, Encoding.Unicode))
        {
            writer.Write((ushort)0);
            writer.Write(valueLength);
            writer.Write(type);
            writer.Write(Encoding.Unicode.GetBytes(key + "\0"));
            Align(stream);
            if (value != null && value.Length != 0) writer.Write(value);
            Align(stream);
            if (children != null && children.Length != 0) writer.Write(children);
            long end = stream.Position;
            stream.Position = 0;
            writer.Write(checked((ushort)end));
            stream.Position = end;
            return stream.ToArray();
        }
    }

    private static byte[] StringValue(string key, string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value + "\0");
        return Block(key, checked((ushort)(bytes.Length / 2)), 1, bytes, null);
    }

    private static byte[] Join(params byte[][] blocks)
    {
        using (MemoryStream stream = new MemoryStream())
        {
            for (int i = 0; i < blocks.Length; i++)
            {
                stream.Write(blocks[i], 0, blocks[i].Length);
                Align(stream);
            }
            return stream.ToArray();
        }
    }

    private static byte[] VersionInfo()
    {
        byte[] strings = Join(
            StringValue("FileDescription", "Peaceful Eco Launcher"),
            StringValue("FileVersion", productVersion),
            StringValue("ProductName", "Peaceful Eco Launcher"),
            StringValue("ProductVersion", productVersion),
            StringValue("LegalCopyright", "EMOCHAN"),
            StringValue("OriginalFilename", "PeacefulEcoLauncher.exe"));
        byte[] table = Block("080404B0", 0, 1, null, strings);
        byte[] stringFileInfo = Block("StringFileInfo", 0, 1, null, table);

        byte[] translation;
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0x0804); // Chinese (Simplified, PRC)
            writer.Write((ushort)1200);   // Unicode code page
            translation = stream.ToArray();
        }
        byte[] translationBlock = Block("Translation", 4, 0, translation, null);
        byte[] varFileInfo = Block("VarFileInfo", 0, 1, null, translationBlock);
        byte[] children = Join(stringFileInfo, varFileInfo);
        return Block("VS_VERSION_INFO", 52, 0, FixedFileInfo(), children);
    }

    public static void Apply(string fileName, string version, ushort fixRevision)
    {
        var match = System.Text.RegularExpressions.Regex.Match(version ?? "", @"^(\d+)\.(\d+)\.(\d+)(?:[ -]?([0-9A-Za-z.-]+))?$");
        if (!match.Success) throw new ArgumentException("Invalid product version", "version");
        major = checked((ushort)int.Parse(match.Groups[1].Value));
        minor = checked((ushort)int.Parse(match.Groups[2].Value));
        patch = checked((ushort)int.Parse(match.Groups[3].Value));
        revision = fixRevision;
        productVersion = version;
        IntPtr update = BeginUpdateResource(fileName, false);
        if (update == IntPtr.Zero)
            throw new InvalidOperationException("BeginUpdateResource failed: " + Marshal.GetLastWin32Error());

        bool committed = false;
        try
        {
            IntPtr type = new IntPtr(16); // RT_VERSION
            IntPtr name = new IntPtr(1);

            // Remove the neutral-language resource emitted by the compiler, if present.
            UpdateResource(update, type, name, 0, IntPtr.Zero, 0);

            byte[] data = VersionInfo();
            if (!UpdateResource(update, type, name, 0x0804, data, (uint)data.Length))
                throw new InvalidOperationException("UpdateResource failed: " + Marshal.GetLastWin32Error());

            if (!EndUpdateResource(update, false))
                throw new InvalidOperationException("EndUpdateResource failed: " + Marshal.GetLastWin32Error());
            committed = true;
        }
        finally
        {
            if (!committed) EndUpdateResource(update, true);
        }
    }
}
'@

Add-Type -TypeDefinition $source -Language CSharp
[PelVersionResource]::Apply((Resolve-Path -LiteralPath $Path).Path, $ProductVersion, $Revision)
