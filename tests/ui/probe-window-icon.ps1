param([Parameter(Mandatory=$true)][int]$ProcessId, [Parameter(Mandatory=$true)][string]$Exe)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class KcIconProbe {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
  public static extern IntPtr LoadLibraryEx(string path, IntPtr hFile, uint flags);
  [DllImport("kernel32.dll", SetLastError=true)]
  public static extern bool FreeLibrary(IntPtr h);
  [DllImport("kernel32.dll", SetLastError=true)]
  public static extern bool EnumResourceNames(IntPtr h, IntPtr type, EnumProc cb, IntPtr param);
  public delegate bool EnumProc(IntPtr h, IntPtr type, IntPtr name, IntPtr param);
  private static int _count = 0;
  private static bool CountCallback(IntPtr h, IntPtr t, IntPtr n, IntPtr p) { _count++; return true; }
  public static int CountResources(string exe, int type) {
    IntPtr mod = LoadLibraryEx(exe, IntPtr.Zero, 2);
    if (mod == IntPtr.Zero) return -1;
    try { _count = 0; EnumResourceNames(mod, new IntPtr(type), CountCallback, IntPtr.Zero); return _count; }
    finally { FreeLibrary(mod); }
  }
  [DllImport("user32.dll")]
  public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)]
  public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder sb, int max);
  public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")]
  public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
  [DllImport("user32.dll")]
  public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
  public static string Title(IntPtr hWnd) {
    var sb = new System.Text.StringBuilder(512);
    GetWindowText(hWnd, sb, sb.Capacity);
    return sb.ToString();
  }
  public static IntPtr FindWindow(int targetPid, string titlePart) {
    IntPtr found = IntPtr.Zero;
    EnumWindows(delegate(IntPtr h, IntPtr l) {
      uint p;
      GetWindowThreadProcessId(h, out p);
      if ((int)p == targetPid && Title(h).Contains(titlePart)) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
}
"@
function Describe-Bitmap([System.Drawing.Bitmap]$bmp) {
  $cx = [int][Math]::Floor($bmp.Width / 2)
  $cy = [int][Math]::Floor($bmp.Height / 2)
  $c = $bmp.GetPixel($cx, $cy)
  $ky = [int][Math]::Floor($bmp.Height * 0.605)
  $k = $bmp.GetPixel($cx, $ky)
  $bx = [int][Math]::Floor($bmp.Width * 0.375)
  $by = [int][Math]::Floor($bmp.Height * 0.695)
  $body = $bmp.GetPixel($bx, $by)
  $corner = $bmp.GetPixel(0, 0)
  return [ordered]@{
    width = $bmp.Width
    height = $bmp.Height
    center = @($c.A, $c.R, $c.G, $c.B)
    keyhole = @($k.A, $k.R, $k.G, $k.B)
    body = @($body.A, $body.R, $body.G, $body.B)
    corner = @($corner.A, $corner.R, $corner.G, $corner.B)
  }
}
function Describe-Handle([IntPtr]$handle) {
  if ($handle -eq [IntPtr]::Zero) { return $null }
  $icon = [System.Drawing.Icon]::FromHandle($handle)
  $bmp = $icon.ToBitmap()
  try { return Describe-Bitmap $bmp } finally { $bmp.Dispose(); $icon.Dispose() }
}

$exePath = (Resolve-Path -LiteralPath $Exe).Path
$rtIcon = [KcIconProbe]::CountResources($exePath, 3)
$rtGroup = [KcIconProbe]::CountResources($exePath, 14)
$assoc = [System.Drawing.Icon]::ExtractAssociatedIcon($exePath)
$assocDesc = $null
if ($null -ne $assoc) { $ab = $assoc.ToBitmap(); try { $assocDesc = Describe-Bitmap $ab } finally { $ab.Dispose(); $assoc.Dispose() } }

$proc = Get-Process -Id $ProcessId -ErrorAction Stop
$hwnd = $proc.MainWindowHandle
if ($hwnd -eq [IntPtr]::Zero) { $hwnd = [KcIconProbe]::FindWindow($ProcessId, 'KEYCOFFER') }
if ($hwnd -eq [IntPtr]::Zero) { throw 'no KEYCOFFER top-level window found for pid' }
$big = [KcIconProbe]::SendMessage($hwnd, 0x007F, [IntPtr]1, [IntPtr]::Zero)
$small = [KcIconProbe]::SendMessage($hwnd, 0x007F, [IntPtr]0, [IntPtr]::Zero)
$result = [ordered]@{
  exe = $exePath
  resources = [ordered]@{ icons = $rtIcon; groups = $rtGroup }
  exeIcon = $assocDesc
  window = [ordered]@{
    handle = $hwnd.ToInt64()
    title = [KcIconProbe]::Title($hwnd)
    big = Describe-Handle $big
    small = Describe-Handle $small
  }
}
$result | ConvertTo-Json -Depth 6 -Compress
