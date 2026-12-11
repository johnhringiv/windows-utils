// SideBlackout: resident hotkey app. Ctrl+Alt+B toggles a black overlay on all non-primary monitors.
// Esc (after clicking the black area) or double-click also restores. Ctrl+Alt+Shift+B quits the app.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class SideBlackout
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000, VK_B = 0x42;
    const int WM_HOTKEY = 0x0312, ID_TOGGLE = 1, ID_QUIT = 2;

    static readonly List<Form> overlays = new List<Form>();

    class BlackForm : Form
    {
        public BlackForm(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            BackColor = Color.Black;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
            DoubleClick += (s, e) => Hide();
        }
        new void Hide() { SideBlackout.HideAll(); }
        protected override bool ShowWithoutActivation { get { return true; } } // don't steal focus
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x80 /*WS_EX_TOOLWINDOW: hide from Alt+Tab*/; return cp; }
        }
    }

    class HotkeyWindow : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == ID_TOGGLE) { if (overlays.Count > 0) HideAll(); else ShowAll(); }
                else if (id == ID_QUIT) { HideAll(); Application.Exit(); }
            }
            base.WndProc(ref m);
        }
    }

    static void ShowAll()
    {
        foreach (var s in Screen.AllScreens)
        {
            if (s.Primary) continue;
            var f = new BlackForm(s.Bounds);
            f.Show();
            f.Bounds = s.Bounds;
            overlays.Add(f);
        }
    }

    internal static void HideAll()
    {
        foreach (var f in overlays) { f.Close(); f.Dispose(); }
        overlays.Clear();
    }

    [STAThread]
    static void Main()
    {
        bool isNew;
        using (var mutex = new Mutex(true, "Local\\SideBlackout", out isNew))
        {
            if (!isNew) return; // already running
            SetProcessDPIAware();
            Application.EnableVisualStyles();

            var hk = new HotkeyWindow();
            hk.CreateHandle(new CreateParams());
            if (!RegisterHotKey(hk.Handle, ID_TOGGLE, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_B))
            {
                MessageBox.Show("Ctrl+Alt+B is already in use by another app.", "SideBlackout");
                return;
            }
            RegisterHotKey(hk.Handle, ID_QUIT, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_B);

            Application.Run();

            UnregisterHotKey(hk.Handle, ID_TOGGLE);
            UnregisterHotKey(hk.Handle, ID_QUIT);
            hk.DestroyHandle();
        }
    }
}
