# Embeds the application manifest (resource type 24, id 1) into a native EXE.
# Without it Windows treats a file named "*update*.exe" as an installer and
# refuses to start it without elevation (ERROR_ELEVATION_REQUIRED).
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Manifest
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Exe)) { throw "missing exe: $Exe" }
if (-not (Test-Path -LiteralPath $Manifest)) { throw "missing manifest: $Manifest" }

$typeName = 'Pel.ManifestEmbedder'
if (-not ('Pel.ManifestEmbedder' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Pel {
    public static class ManifestEmbedder {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr BeginUpdateResource(string fileName, bool deleteExisting);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool UpdateResource(IntPtr handle, IntPtr type, IntPtr name, ushort language, byte[] data, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool EndUpdateResource(IntPtr handle, bool discard);

        public static void Embed(string exePath, string manifestPath, ushort language) {
            byte[] data = File.ReadAllBytes(manifestPath);
            IntPtr module = BeginUpdateResource(exePath, false);
            if (module == IntPtr.Zero) throw new IOException("BeginUpdateResource failed: " + Marshal.GetLastWin32Error());
            try {
                if (!UpdateResource(module, new IntPtr(24), new IntPtr(1), language, data, data.Length)) {
                    throw new IOException("UpdateResource failed: " + Marshal.GetLastWin32Error());
                }
            } catch {
                EndUpdateResource(module, true);
                throw;
            }
            if (!EndUpdateResource(module, false)) throw new IOException("EndUpdateResource failed: " + Marshal.GetLastWin32Error());
        }
    }
}
'@
}
[Pel.ManifestEmbedder]::Embed((Resolve-Path -LiteralPath $Exe).Path, (Resolve-Path -LiteralPath $Manifest).Path, 1033)
Write-Host ("manifest embedded: " + (Split-Path -Leaf $Exe))
