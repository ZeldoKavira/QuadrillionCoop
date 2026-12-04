# Drive the Quadrillion Carrots window: screenshot it, or click / press keys in it.
#   gamewin.ps1 shot <out.png>        bring to front + capture the window
#   gamewin.ps1 click <x> <y>         left click at window-relative pixel (as in the screenshot)
#   gamewin.ps1 key <VK hex>          press a virtual key (e.g. 0x1B Esc, 0x0D Enter)
param([string]$cmd, [string]$a, [string]$b)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte sc, uint f, IntPtr e);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint type);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  public static IntPtr UnityWindow(uint pid) {
    IntPtr h = IntPtr.Zero;
    while ((h = FindWindowEx(IntPtr.Zero, h, "UnityWndClass", null)) != IntPtr.Zero) { uint p; GetWindowThreadProcessId(h, out p); if (p == pid) return h; }
    return IntPtr.Zero;
  }
  public struct RECT { public int L, T, R, B; }
  public struct POINT { public int X, Y; }
}
"@
[W]::SetProcessDPIAware() | Out-Null
$p = Get-Process "Quadrillion_Carrots" -ErrorAction Stop | Select-Object -First 1
$h = [W]::UnityWindow([uint32]$p.Id); if ($h -eq [IntPtr]::Zero) { throw "no Unity window" }
if ([W]::IsIconic($h)) { [W]::ShowWindow($h, 9) | Out-Null }   # only un-minimize; never change size/mode
[W]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 400
$cr = New-Object W+RECT; [W]::GetClientRect($h, [ref]$cr) | Out-Null
$pt = New-Object W+POINT; [W]::ClientToScreen($h, [ref]$pt) | Out-Null
$w = $cr.R; $hh = $cr.B
switch ($cmd) {
  "shot" {
    $bmp = New-Object System.Drawing.Bitmap $w, $hh
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($pt.X, $pt.Y, 0, 0, $bmp.Size)
    $bmp.Save($a, [System.Drawing.Imaging.ImageFormat]::Png)
    "client ${w}x${hh} at $($pt.X),$($pt.Y)"
  }
  "click" {
    if ([int]$a -lt 0 -or [int]$b -lt 0 -or [int]$a -ge $w -or [int]$b -ge $hh) { throw "click $a,$b outside game client ${w}x${hh}" }
    [W]::SetCursorPos($pt.X + [int]$a, $pt.Y + [int]$b) | Out-Null
    Start-Sleep -Milliseconds 150
    [W]::mouse_event(0x2, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 80
    [W]::mouse_event(0x4, 0, 0, 0, [IntPtr]::Zero)
    "clicked $a,$b"
  }
  "max" { [W]::ShowWindow($h, 3) | Out-Null; "maximized" }
  "key" {
    $vk = [Convert]::ToByte($a, 16)
    $sc = [byte][W]::MapVirtualKey($vk, 0)
    [W]::keybd_event($vk, $sc, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 120
    [W]::keybd_event($vk, $sc, 2, [IntPtr]::Zero)
    "pressed $a"
  }
}
