param([string]$Target, [string]$Payload, [string]$Manifest, [string]$Icon, [string]$Repair, [string]$NormalLaunch, [string]$Updater)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
public static class PelNativeResources {
 [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
 [DllImport("kernel32.dll")] static extern IntPtr FindResourceEx(IntPtr h,IntPtr type,IntPtr name,ushort lang);
 [DllImport("kernel32.dll")] static extern uint SizeofResource(IntPtr h,IntPtr resource);
 [DllImport("kernel32.dll")] static extern IntPtr LoadResource(IntPtr h,IntPtr resource);
 [DllImport("kernel32.dll")] static extern IntPtr LockResource(IntPtr resource);
 [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr h);
 [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr BeginUpdateResource(string file, bool remove);
 [DllImport("kernel32.dll", SetLastError=true)] static extern bool UpdateResource(IntPtr h,IntPtr type,IntPtr name,ushort language,byte[] data,uint size);
 [DllImport("kernel32.dll", SetLastError=true)] static extern bool EndUpdateResource(IntPtr h,bool discard);
 static void Add(IntPtr h,int type,int name,byte[] data) { if(!UpdateResource(h,(IntPtr)type,(IntPtr)name,0,data,(uint)data.Length))throw new System.ComponentModel.Win32Exception(); }
 public static void Embed(string target,string payload,string manifest,string icon,string repair,string normalLaunch,string updater) {
  IntPtr h=BeginUpdateResource(target,false);if(h==IntPtr.Zero)throw new System.ComponentModel.Win32Exception();bool ok=false;
  try {
   Add(h,10,201,File.ReadAllBytes(payload));Add(h,10,202,File.ReadAllBytes(repair));Add(h,10,203,File.ReadAllBytes(normalLaunch));Add(h,24,1,File.ReadAllBytes(manifest));
   if(updater!=null && updater.Length>0)Add(h,10,204,File.ReadAllBytes(updater));
   IntPtr library=LoadLibraryEx(payload,IntPtr.Zero,2);
   try { IntPtr entry=FindResourceEx(library,(IntPtr)16,(IntPtr)1,0x0804); if(entry==IntPtr.Zero)throw new InvalidOperationException("Missing version resource");
    byte[] version=new byte[SizeofResource(library,entry)];Marshal.Copy(LockResource(LoadResource(library,entry)),version,0,version.Length);
    if(!UpdateResource(h,(IntPtr)16,(IntPtr)1,0x0804,version,(uint)version.Length))throw new System.ComponentModel.Win32Exception();
   } finally {if(library!=IntPtr.Zero)FreeLibrary(library);}
   byte[] ico=File.ReadAllBytes(icon);int count=BitConverter.ToUInt16(ico,4);
   using(var buffer=new MemoryStream())using(var writer=new BinaryWriter(buffer)) {
    writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)count);
    for(int i=0;i<count;i++) { int start=6+i*16;int size=BitConverter.ToInt32(ico,start+8);int offset=BitConverter.ToInt32(ico,start+12);byte[] image=new byte[size];Buffer.BlockCopy(ico,offset,image,0,size);Add(h,3,i+1,image);writer.Write(ico,start,12);writer.Write((ushort)(i+1)); }
    Add(h,14,1,buffer.ToArray());
   }
   ok=true;
  } finally { if(!EndUpdateResource(h,!ok))throw new System.ComponentModel.Win32Exception(); }
 }
}
'@
[PelNativeResources]::Embed($Target,$Payload,$Manifest,$Icon,$Repair,$NormalLaunch,$Updater)
