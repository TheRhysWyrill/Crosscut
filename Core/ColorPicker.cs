using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CrossCut.Core;

/// <summary>
/// The Windows colour picker behind the accent's Custom swatch, the same job
/// the Electron settings window gives to &lt;input type="color"&gt;.
/// </summary>
public static class ColorPicker
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct ChooseColorArgs
    {
        public int Size;
        public IntPtr Owner;
        public IntPtr Instance;
        public int Result;
        public IntPtr Custom;
        public int Flags;
        public IntPtr Data;
        public IntPtr Hook;
        public IntPtr Template;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool ChooseColor(ref ChooseColorArgs args);

    // The sixteen custom wells Windows remembers between calls.
    private static readonly int[] Custom = new int[16];
    private static GCHandle _customHandle;

    public static string? Pick(Window? owner, string current)
    {
        if (!_customHandle.IsAllocated) _customHandle = GCHandle.Alloc(Custom, GCHandleType.Pinned);

        var args = new ChooseColorArgs
        {
            Size = Marshal.SizeOf<ChooseColorArgs>(),
            Owner = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle,
            Custom = _customHandle.AddrOfPinnedObject(),
            Result = ColorRef(current),
            Flags = 0x1 | 0x2, // CC_RGBINIT | CC_FULLOPEN
        };

        if (!ChooseColor(ref args)) return null;

        var red = (byte)(args.Result & 0xFF);
        var green = (byte)((args.Result >> 8) & 0xFF);
        var blue = (byte)((args.Result >> 16) & 0xFF);
        return $"#{red:x2}{green:x2}{blue:x2}";
    }

    /// <summary>COLORREF is 0x00BBGGRR, not the other way round.</summary>
    private static int ColorRef(string hex)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            return color.R | (color.G << 8) | (color.B << 16);
        }
        catch
        {
            return 0x3CA3F0;
        }
    }
}
