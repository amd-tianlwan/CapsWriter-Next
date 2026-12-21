# Renders the windows of one process to PNG files with PrintWindow, for checking the UI during development.
# PrintWindow draws only the window's own content, so other windows on screen are never captured.
param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$TitleLike = ""
)

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
public static class WinShot {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    public static List<string> Capture(uint pid, string dir, string titleLike) {
        var saved = new List<string>();
        var handles = new List<IntPtr>();
        EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) handles.Add(h); return true; }, IntPtr.Zero);
        int i = 0;
        foreach (var h in handles) {
            var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
            var title = sb.ToString();
            if (titleLike.Length > 0 && title.IndexOf(titleLike, StringComparison.OrdinalIgnoreCase) < 0) continue;
            RECT r; GetWindowRect(h, out r);
            int w = r.R - r.L, ht = r.B - r.T;
            if (w < 20 || ht < 20) continue;
            using (var bmp = new Bitmap(w, ht)) {
                using (var g = Graphics.FromImage(bmp)) {
                    var hdc = g.GetHdc();
                    PrintWindow(h, hdc, 2);
                    g.ReleaseHdc(hdc);
                }
                var file = System.IO.Path.Combine(dir, string.Format("shot-{0:HHmmss-fff}-{1}.png", DateTime.Now, i++));
                bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                saved.Add(file + "\t" + w + "x" + ht + "\t" + title);
            }
        }
        return saved;
    }
}
"@ -ReferencedAssemblies System.Drawing
[WinShot]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
[WinShot]::Capture([uint32]$ProcessId, $OutDir, $TitleLike)
