using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Tideway.Core.Models;

namespace Tideway.App.Services;

/// <summary>
/// 纯 Win32 轻量级系统托盘服务（零第三方依赖、极低内存、原生右键菜单）。
/// </summary>
public sealed class Win32TrayIconService : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 1;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const int CMD_OPEN = 1001;
    private const int CMD_SYSPROXY = 1002;
    private const int CMD_MODE_RULE = 1003;
    private const int CMD_MODE_GLOBAL = 1004;
    private const int CMD_MODE_DIRECT = 1005;
    private const int CMD_EXIT = 1006;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly LocalizationService _loc;
    private readonly WndProcDelegate _wndProcDelegate;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _added;
    private bool _sysProxyEnabled;
    private ProxyRunMode _currentMode = ProxyRunMode.Rule;

    public event Action? OpenRequested;
    public event Action<bool>? SystemProxyToggled;
    public event Action<ProxyRunMode>? ModeSelected;
    public event Action? ExitRequested;

    public Win32TrayIconService(LocalizationService loc)
    {
        _loc = loc;
        _wndProcDelegate = WndProc;
        CreateHiddenWindowAndIcon();
    }

    private void CreateHiddenWindowAndIcon()
    {
        var className = "TidewayTrayMsgWindow_" + Guid.NewGuid().ToString("N")[..8];
        var hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInst,
            lpszClassName = className
        };
        RegisterClassExW(ref wc);

        _hwnd = CreateWindowExW(0, className, "TidewayTray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        _hIcon = BuildWaveBadgeIcon();

        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = _loc.T("AppName")
        };
        _added = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    public void UpdateState(string tooltip, bool sysProxyEnabled, ProxyRunMode mode)
    {
        _sysProxyEnabled = sysProxyEnabled;
        _currentMode = mode;
        if (!_added || _hwnd == IntPtr.Zero) return;

        var safeTip = tooltip.Length > 125 ? tooltip[..125] : tooltip;
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_TIP,
            szTip = safeTip
        };
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYICON)
        {
            var evt = (uint)(lParam.ToInt64() & 0xFFFF);
            if (evt == WM_LBUTTONUP || evt == WM_LBUTTONDBLCLK)
            {
                OpenRequested?.Invoke();
            }
            else if (evt == WM_RBUTTONUP)
            {
                ShowContextMenu();
            }
            return IntPtr.Zero;
        }

        if (msg == WM_COMMAND)
        {
            var cmd = (int)(wParam.ToInt64() & 0xFFFF);
            switch (cmd)
            {
                case CMD_OPEN: OpenRequested?.Invoke(); break;
                case CMD_SYSPROXY: SystemProxyToggled?.Invoke(!_sysProxyEnabled); break;
                case CMD_MODE_RULE: ModeSelected?.Invoke(ProxyRunMode.Rule); break;
                case CMD_MODE_GLOBAL: ModeSelected?.Invoke(ProxyRunMode.Global); break;
                case CMD_MODE_DIRECT: ModeSelected?.Invoke(ProxyRunMode.Direct); break;
                case CMD_EXIT: ExitRequested?.Invoke(); break;
            }
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_OPEN, _loc.T("Tray_Open"));
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING | (_sysProxyEnabled ? MF_CHECKED : 0), (UIntPtr)CMD_SYSPROXY, _loc.T("Control_SystemProxy"));
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING | (_currentMode == ProxyRunMode.Rule ? MF_CHECKED : 0), (UIntPtr)CMD_MODE_RULE, _loc.T("Control_ModeRule"));
            AppendMenuW(menu, MF_STRING | (_currentMode == ProxyRunMode.Global ? MF_CHECKED : 0), (UIntPtr)CMD_MODE_GLOBAL, _loc.T("Control_ModeGlobal"));
            AppendMenuW(menu, MF_STRING | (_currentMode == ProxyRunMode.Direct ? MF_CHECKED : 0), (UIntPtr)CMD_MODE_DIRECT, _loc.T("Control_ModeDirect"));
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)CMD_EXIT, _loc.T("Tray_Exit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            TrackPopupMenu(menu, TPM_BOTTOMALIGN | TPM_LEFTALIGN | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr BuildWaveBadgeIcon()
    {
        // 优先加载水泽 Naiad 定稿双境切面水滴多尺寸 .ico（16x16 锐利帧）
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "naiad.ico");
        if (File.Exists(icoPath))
        {
            const uint IMAGE_ICON = 1;
            const uint LR_LOADFROMFILE = 0x0010;
            var hIco = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
            if (hIco != IntPtr.Zero) return hIco;
        }

        // 回退绘制
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bgBrush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(255, 56, 182, 200),
                Color.FromArgb(255, 11, 79, 138),
                45f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
        }
        return bmp.GetHicon();
    }

    public void Dispose()
    {
        if (_added && _hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }
}
