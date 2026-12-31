param([string]$AssemblyPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'build/.compile/PEL.Managed.exe'))
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
# No Form.Show(), WebView initialization, or desktop input. Intercept the commands
# before Windows can act on them, and probe only our hidden form's own HWND.
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
Add-Type -ReferencedAssemblies System.Windows.Forms,System.Drawing -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using System.Runtime.InteropServices;
public class ChromeFixture : NativeWindow
{
    [DllImport("user32.dll")] static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int x, int y, int right, int bottom);
    [DllImport("gdi32.dll")] static extern bool PtInRegion(IntPtr region, int x, int y);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int key, out int value, int size);
    static bool expectDwm;
    static bool CanUseDwmCorners() {
        if (Environment.OSVersion.Version < new Version(10,0,22000) || SystemInformation.TerminalServerSession)
            return false;
        // Probe a separate hidden HWND: don't change the preference under test,
        // or let a launcher that always falls back to a region pass on Win11.
        using (var probe = new Form { ShowInTaskbar=false }) {
            int round=2;
            return DwmSetWindowAttribute(probe.Handle,33,ref round,4)==0;
        }
    }
    static void CheckCorners(Form form, string stage, bool resizing=false, bool maximized=false, bool? simulated=null) {
        var hwnd=form.Handle; // force OnHandleCreated before reading the corner policy
        const BindingFlags f=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=form.GetType();
        bool system=(bool)type.GetField("_systemCorners",f).GetValue(form);
        int radius=(int)type.GetProperty("WindowCornerRadius",f).GetValue(form,null);
        bool expected=simulated ?? expectDwm;
        if (system!=expected || radius!=(expected ? 8 : 13))
            throw new Exception("Unexpected corner policy: "+stage+" system="+system+" radius="+radius);
        int preference;
        // The setting is readable on some builds only. DWM itself squares a
        // maximized window; only a live resize requests DWMWCP_DONOTROUND.
        if (!simulated.HasValue && expectDwm && DwmGetWindowAttribute(hwnd,33,out preference,4)==0 && preference!=(resizing ? 1 : 2))
            throw new Exception("Unexpected DWM corner preference: "+stage+" value="+preference);
        var region=CreateRectRgn(0,0,0,0);
        if (region==IntPtr.Zero) throw new Exception("Cannot allocate test region");
        try {
            int kind=GetWindowRgn(hwnd,region);
            if (expected || resizing || maximized) {
                if (kind!=0) throw new Exception("Unexpected hard window clip: "+stage);
                return;
            }
            int x=form.Width-1, y=form.Height-1;
            if (kind!=3 ||
                PtInRegion(region,0,0) || PtInRegion(region,x,0) ||
                PtInRegion(region,0,y) || PtInRegion(region,x,y))
                throw new Exception("Missing rounded corners: "+stage);
            if (!PtInRegion(region,x/2,0) || !PtInRegion(region,x/2,y) ||
                !PtInRegion(region,0,y/2) || !PtInRegion(region,x,y/2))
                throw new Exception("Region clips a straight edge: "+stage);
        } finally { DeleteObject(region); }
    }
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int key, ref int value, int size);
    public int Command;
    private System.Drawing.Point? restoreAt { get; set; }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x0112) { Command = (int)m.WParam; m.Result = IntPtr.Zero; return; }
        // Model the shell choosing a new anchor when pulling a window down.
        if (restoreAt.HasValue && m.Msg == 0x46 && m.LParam != IntPtr.Zero) { // WM_WINDOWPOSCHANGING
            int x = 2*IntPtr.Size; // WINDOWPOS: hwnd, hwndInsertAfter, x, y, cx, cy, flags
            if ((Marshal.ReadInt32(m.LParam,x+16) & 2)==0) { // !SWP_NOMOVE
                Marshal.WriteInt32(m.LParam,x,restoreAt.Value.X);
                Marshal.WriteInt32(m.LParam,x+4,restoreAt.Value.Y);
                restoreAt=null;
            }
        }
        base.WndProc(ref m);
    }
    public static void LoadDependencies(Assembly managed) {
        managed.GetType("Pel.WebAssets", true).GetMethod("RegisterWebViewDependencies",
            BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
    }
    public static void Test(Assembly managed) {
        const BindingFlags f=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
        var type = managed.GetType("Pel.MainForm",true);
        expectDwm=CanUseDwmCorners();
        using(var form = (Form)Activator.CreateInstance(type)) {
            var cp = (CreateParams)type.GetProperty("CreateParams", f).GetValue(form,null);
            const int frame = 0x00CF0000; // WS_OVERLAPPEDWINDOW
            if ((cp.Style & frame) != frame || form.FormBorderStyle!=FormBorderStyle.None)
                throw new Exception("Expected normal system styles and a custom WebView caption");
            // Reproduce the HWND change during RevealWindow, without showing
            // the form or invoking the fade timer that activates it.
            CheckCorners(form,"initial handle");
            // Simulate losing and regaining system rounding. The HWND must
            // drop the binary mask as soon as DWM takes over, even at equal size.
            var corners=type.GetMethod("SetSystemCorners",f);
            foreach (bool system in new[]{false, true, false, expectDwm}) {
                corners.Invoke(form,new object[]{system});
                CheckCorners(form,"simulated capability change",simulated:system);
            }
            Console.WriteLine("PASS: simulated system/custom corner handoff, same HWND and size");
            form.ShowInTaskbar=true;
            form.Opacity=0.5;
            form.Opacity=1;
            CheckCorners(form,"taskbar reveal");
            form.ShowInTaskbar=false;
            CheckCorners(form,"second handle creation");
            var w=form.Handle;
            var display = Screen.FromHandle(w);
            var info = Marshal.AllocHGlobal(40);
            try {
                var coords = new int[10];
                Marshal.Copy(coords,0,info,10);
                var msg = Message.Create(w,0x0024,IntPtr.Zero,info); // WM_GETMINMAXINFO
                type.GetMethod("WndProc",f).Invoke(form,new object[]{msg});
                Marshal.Copy(info,coords,0,10);
                if(coords[2]!=display.WorkingArea.Width || coords[3]!=display.WorkingArea.Height ||
                   coords[4]!=display.WorkingArea.Left-display.Bounds.Left || coords[5]!=display.WorkingArea.Top-display.Bounds.Top ||
                   coords[6]<=0 || coords[7]<=0 || coords[6]>coords[2] || coords[7]>coords[3])
                    throw new Exception("Maximize covered the taskbar or broke size constraints");
            } finally {Marshal.FreeHGlobal(info);}
            form.Width+=32;
            form.Height+=24;
            if(form.Visible || form.ClientSize!=form.Size) throw new Exception("Missing full client area");
            CheckCorners(form,"resize");
            // Deliver both WebView messages before the deferred native handoff.
            // The callback must see that its press has already been consumed.
            var start=type.GetMethod("BeginSystemMove",f);
            var finish=type.GetMethod("FinishQuickResize",f);
            var initial=form.Bounds;
            long serial=0;
            foreach(var edge in new[]{"top","bottom","left","right","topleft","topright","bottomleft","bottomright"}) {
                var press=new Dictionary<string,object> {{"gesture",++serial},{"x",1},{"y",1}};
                start.Invoke(form,new object[]{edge,press});
                bool left=edge.EndsWith("left"),right=edge.EndsWith("right");
                bool top=edge.StartsWith("top"),bottom=edge.StartsWith("bottom");
                var delta=new object[]{serial, left ? -24L : 24L, top ? -12L : 12L};
                finish.Invoke(form,new object[]{serial+1,24L,12L});
                if(form.Bounds!=initial) throw new Exception("Unrelated mouseup changed bounds");
                finish.Invoke(form,delta);
                finish.Invoke(form,delta);
                Application.DoEvents();
                var expected=Rectangle.FromLTRB(initial.Left-(left?24:0),initial.Top-(top?12:0),
                    initial.Right+(right?24:0),initial.Bottom+(bottom?12:0));
                if(form.Bounds!=expected) throw new Exception("Quick resize "+edge+" expected "+expected+" got "+form.Bounds);
                form.Bounds=initial;
            }
            var clamp=type.GetMethod("DraggedBounds",BindingFlags.Static|BindingFlags.NonPublic);
            var rect=new Rectangle(-1400,100,1360,840);
            var small=(Rectangle)clamp.Invoke(null,new object[]{rect,"topleft",700,500,new Size(1120,640)});
            if(small!=new Rectangle(-1160,300,1120,640)) throw new Exception("Minimum size moved opposite corner");
            start.Invoke(form,new object[]{"right",new Dictionary<string,object>{{"gesture",++serial},{"x",form.Width-1},{"y",30}}});
            type.GetMethod("BeginSystemMoveLoop",f).Invoke(form,null);
            finish.Invoke(form,new object[]{serial,150L,0L});
            if(form.Bounds!=initial) throw new Exception("Native handoff applied the DOM delta twice");
            Console.WriteLine("PASS: eight quick drags, native ownership, duplicate releases and minimum size on negative coordinates");
            form.Width+=16;
            if ((bool)type.GetField("_interactiveResizeActive",f).GetValue(form))
                throw new Exception("A caption restore must not toggle the glass resize fallback");
            type.GetMethod("BeginInteractiveResize",f).Invoke(form,null);
            form.Width+=8;
            CheckCorners(form,"live resize",true);
            type.GetMethod("EndSystemMoveLoop",f).Invoke(form,null);
            CheckCorners(form,"end of native resize");
            // A hidden form doesn't get the real WM_SIZE notifications.
            var resize=type.GetMethod("OnResize",f);
            form.WindowState=FormWindowState.Maximized;
            resize.Invoke(form,new object[]{EventArgs.Empty});
            // A hidden HWND isn't zoomed: the nested SetWindowRgn notification
            // can reset the managed state. Verify the actual mask it produced.
            CheckCorners(form,"maximized",maximized:true);
            form.WindowState=FormWindowState.Normal;
            resize.Invoke(form,new object[]{EventArgs.Empty});
            CheckCorners(form,"restore from maximized");
            Console.WriteLine("PASS: "+(expectDwm ? "DWM 8 DIP without HRGN" : "13 DIP rounded region and full edges")+
                " after taskbar reveal, handle recreation, resize and restore");
            var probe=new ChromeFixture();
            probe.AssignHandle(w);
            try {
                foreach(var cmd in new[]{0xF020,0xF030,0xF120}) {
                    probe.Command=0;
                    type.GetMethod("RunWindowCommand",f).Invoke(form,new object[]{cmd});
                    if(probe.Command!=cmd) throw new Exception("System command mismatch");
                }
            } finally {probe.ReleaseHandle();}
            Console.WriteLine("PASS: hidden form, full client bounds, work area, minimize, maximize and restore");
        }
        // Real WM_WINDOWPOSCHANGED nesting, without activating a visible app.
        using (var form = (Form)Activator.CreateInstance(type)) {
            form.Shown -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler),form,type.GetMethod("OnShownAsync",f));
            form.Opacity=0;
            form.ShowInTaskbar=false;
            var h=form.Handle;
            int one=1;
            DwmSetWindowAttribute(h,3,ref one,4); // disable animations for this fixture only
            bool cloaked=DwmSetWindowAttribute(h,13,ref one,4)==0;
            var probe=new ChromeFixture();
            probe.AssignHandle(h);
            try {
                ShowWindow(h,4); // SW_SHOWNOACTIVATE
                var work=Screen.FromHandle(h).WorkingArea;
                form.SetBounds(work.X+12,work.Y+12,1145,650);
                var web=(Control)type.GetProperty("Browser",f).GetValue(form,null);
                if (cloaked) {
                    // WM_GETMINMAXINFO alone doesn't include the invisible borders
                    // Windows can add to the final maximized window rectangle.
                    var normal=form.Bounds;
                    type.GetMethod("BeginSystemMoveLoop",f).Invoke(form,null);
                    type.GetMethod("BeginInteractiveResize",f).Invoke(form,null);
                    for (int i=1;i<=8;i++) {
                        form.SetBounds(normal.Left-i,normal.Top-i,normal.Width+i,normal.Height+i);
                        if (web.Bounds!=form.ClientRectangle)
                            throw new Exception("WebView origin drifted on top-left resize: "+web.Bounds);
                    }
                    type.GetMethod("EndSystemMoveLoop",f).Invoke(form,null);
                    form.Bounds=normal;
                    if (web.Bounds!=form.ClientRectangle) throw new Exception("WebView offset after resize");
                    form.Opacity=1; // cloaked, but allow Crystal to request its real backdrop
                    foreach (var theme in new[]{"classic-light","classic-dark","liquid-light","liquid-dark","crystal"}) {
                        type.GetField("_darkThemeEnabled",f).SetValue(form,theme.EndsWith("-dark"));
                        type.GetMethod("ApplyWindowTheme",f).Invoke(form,new object[]{theme.Split('-')[0],theme=="crystal",false});
                        ShowWindow(h,3); // SW_SHOWMAXIMIZED
                        CheckCorners(form,"native maximize "+theme,maximized:true);
                        var client=form.RectangleToScreen(form.ClientRectangle);
                        var page=web.RectangleToScreen(web.ClientRectangle);
                        if (form.WindowState!=FormWindowState.Maximized || form.Bounds!=work || client!=work || page!=work)
                            throw new Exception(theme+" maximize: frame="+form.Bounds+" client="+client+" page="+page+" expected "+work);
                        ShowWindow(h,4); // SW_SHOWNOACTIVATE
                        CheckCorners(form,"native restore from maximize "+theme);
                        const int frame=0x00CF0000;
                        if (form.Bounds!=normal || form.ClientSize!=normal.Size || web.RectangleToScreen(web.ClientRectangle)!=normal ||
                            (GetWindowLongW(h,-16)&frame)!=frame)
                            throw new Exception(theme+" restore lost the original bounds or frame styles");
                    }
                    Console.WriteLine("PASS: five themes, maximized frame, client and WebView match work area and restore without insets");
                }
                for (int i=0;i<20;i++) {
                    if (i==10) form.Size=new System.Drawing.Size(1184,685);
                    var expected=form.Bounds;
                    ShowWindow(h,7); // SW_SHOWMINNOACTIVE
                    if (form.WindowState!=FormWindowState.Minimized || web.Visible || web.Size!=expected.Size)
                        throw new Exception("WebView was resized to the minimized window");
                    if (i==19) {
                        expected.Offset(8,10);
                        probe.restoreAt=expected.Location;
                    }
                    ShowWindow(h,4);
                    if (form.WindowState!=FormWindowState.Normal || form.Bounds!=expected ||
                        !web.Visible || web.Bounds!=form.ClientRectangle || probe.restoreAt.HasValue)
                        throw new Exception("Restore "+i+": expected "+expected+", got "+form.Bounds+" web="+web.Bounds);
                    CheckCorners(form,"native restore");
                }
            } finally { probe.ReleaseHandle(); }
            Console.WriteLine("PASS: 20 real minimize/restore cycles, native anchor, stable bounds and WebView visibility");
            if (cloaked) {
                // Exercise the actual second-launch WndProc, never a running user's PEL.
                int wake=(int)managed.GetType("Pel.Program",true).GetField("ActivateMessage",
                    BindingFlags.Static|BindingFlags.NonPublic).GetRawConstantValue();
                var web=(Control)type.GetProperty("Browser",f).GetValue(form,null);
                web.Hide();
                SendMessage(h,wake,IntPtr.Zero,IntPtr.Zero);
                if(web.Visible) throw new Exception("Second launch interrupted startup");
                type.GetField("_revealed",f).SetValue(form,true);
                foreach (var cmd in new[]{4,3}) {
                    ShowWindow(h,cmd);
                    var expected=cmd==3 ? Screen.FromHandle(h).WorkingArea : form.Bounds;
                    var state=cmd==3 ? FormWindowState.Maximized : FormWindowState.Normal;
                    foreach (bool minimize in new[]{false,true,false}) {
                        if (minimize) ShowWindow(h,7);
                        else web.Hide(); // stale visibility without a WM_SIZE notification
                        SendMessage(h,wake,IntPtr.Zero,IntPtr.Zero);
                        if(form.WindowState!=state || form.Bounds!=expected ||
                            !web.Visible || web.Bounds!=form.ClientRectangle)
                            throw new Exception("Second launch failed: "+state+" minimized="+minimize);
                    }
                }
                Console.WriteLine("PASS: second launch preserves normal/maximized bounds and restores the WebView");
            }
        }
    }
}
"@
[ChromeFixture]::LoadDependencies($asm)
[ChromeFixture]::Test($asm)
