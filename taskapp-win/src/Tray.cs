// Значок в области уведомлений. Виден, пока окно скрыто.
// Меню: Открыть / Настройки… (прокси) / Запускать вместе с Windows (галочка) / Выйти.
// Напоминание страницы (мигающий заголовок «⏰ …» / «⚠️ …») показывается красной точкой
// на значке, текстом всплывающей подсказки и — для нового напоминания при скрытом окне —
// уведомлением Windows.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Sosimple
{
    internal sealed class TrayIcon : IDisposable
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        readonly NotifyIcon icon;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem miOpen, miSettings, miAutostart, miExit;
        readonly Icon normalIcon, alertIcon;
        readonly string runValueName;
        string lang = "ru";
        string lastNotified;
        bool hintShown;

        public event Action OpenRequested;
        public event Action SettingsRequested;
        public event Action ExitRequested;

        public bool IconVisible { get { return icon.Visible; } }
        public string Tooltip { get { return icon.Text; } }
        public bool AlertShown { get; private set; }
        /// <summary>Язык меню: "ru" или "en".</summary>
        public string Language { get { return lang; } }
        /// <summary>Подписи пунктов меню по порядку (для самопроверки).</summary>
        public string[] MenuTexts()
        {
            List<string> r = new List<string>();
            foreach (ToolStripItem it in menu.Items) if (!(it is ToolStripSeparator)) r.Add(it.Text);
            return r.ToArray();
        }
        public string AutostartCommand { get { return "\"" + Application.ExecutablePath + "\" --background"; } }

        public TrayIcon(Icon baseIcon, Image baseImage, string autostartValueName)
        {
            runValueName = autostartValueName;
            normalIcon = baseIcon;
            alertIcon = BuildAlertIcon(baseImage);
            icon = new NotifyIcon();
            icon.Icon = normalIcon;
            icon.Visible = false;
            menu = new ContextMenuStrip();
            miOpen = new ToolStripMenuItem();
            miOpen.Click += delegate { if (OpenRequested != null) OpenRequested(); };
            miSettings = new ToolStripMenuItem();
            miSettings.Click += delegate { if (SettingsRequested != null) SettingsRequested(); };
            miAutostart = new ToolStripMenuItem();
            miAutostart.Click += delegate { SetAutostart(!GetAutostart()); miAutostart.Checked = GetAutostart(); };
            miExit = new ToolStripMenuItem();
            miExit.Click += delegate { if (ExitRequested != null) ExitRequested(); };
            menu.Items.Add(miOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miSettings);
            menu.Items.Add(miAutostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            menu.Opening += delegate { miAutostart.Checked = GetAutostart(); };
            icon.ContextMenuStrip = menu;
            icon.MouseClick += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left && OpenRequested != null) OpenRequested(); };
            icon.BalloonTipClicked += delegate { if (OpenRequested != null) OpenRequested(); };
            UpdateTexts();
        }

        public void SetLanguage(string value)
        {
            string v = value == "en" ? "en" : "ru";
            if (v == lang) return;
            lang = v;
            UpdateTexts();
        }

        string T(string ru, string en) { return lang == "en" ? en : ru; }

        void UpdateTexts()
        {
            miOpen.Text = T("Открыть", "Open");
            miSettings.Text = T("Настройки…", "Settings…");
            miAutostart.Text = T("Запускать вместе с Windows", "Start with Windows");
            miExit.Text = T("Выйти", "Exit");
            if (!AlertShown) icon.Text = T("Задачи", "Tasks");
        }

        /// <summary>withHint — один раз за запуск объяснить, что программа продолжает работать.</summary>
        public void ShowIcon(bool withHint)
        {
            icon.Visible = true;
            if (withHint && !hintShown)
            {
                hintShown = true;
                ShowBalloon(T("Программа продолжает работать в области уведомлений", "The app keeps running in the notification area"),
                    T("Щёлкните значок, чтобы открыть окно. Выход — через правый клик по значку.", "Click the icon to open the window. To quit, right-click the icon."));
            }
        }

        public void HideIcon() { icon.Visible = false; }

        /// <summary>text == null — напоминание закончилось; иначе текст мигающего заголовка страницы.</summary>
        public void SetAlert(string text, bool notify)
        {
            if (text == null)
            {
                AlertShown = false;
                lastNotified = null;
                icon.Icon = normalIcon;
                icon.Text = T("Задачи", "Tasks");
                return;
            }
            AlertShown = true;
            icon.Icon = alertIcon;
            icon.Text = Truncate(text, 120);
            if (notify && icon.Visible && text != lastNotified)
            {
                lastNotified = text;
                ShowBalloon(T("Задачи", "Tasks"), Truncate(text, 250));
            }
        }

        void ShowBalloon(string title, string body)
        {
            try
            {
                icon.BalloonTipTitle = title;
                icon.BalloonTipText = body;
                icon.BalloonTipIcon = ToolTipIcon.None;
                icon.ShowBalloonTip(10000);
            }
            catch { }
        }

        // --- автозапуск: HKCU\Software\Microsoft\Windows\CurrentVersion\Run ---

        public bool GetAutostart()
        {
            try
            {
                string v = AutostartValue;
                if (v == null) return false;
                // папку переносили — путь в автозапуске сам поправится
                if (!string.Equals(v, AutostartCommand, StringComparison.OrdinalIgnoreCase)) SetAutostart(true);
                return true;
            }
            catch { return false; }
        }

        public void SetAutostart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(runValueName, AutostartCommand, RegistryValueKind.String);
                else k.DeleteValue(runValueName, false);
            }
        }

        public string AutostartValue
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    object v = k == null ? null : k.GetValue(runValueName);
                    return v as string;
                }
            }
        }

        // --- значок с красной точкой (из исходного PNG: у PNG-кадров .ico нет растра для рисования) ---
        static Icon BuildAlertIcon(Image source)
        {
            const int size = 64;
            using (Bitmap bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bmp))
            using (Image small = ScaleDown(source, size))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.DrawImage(small, 0, 0, size, size);
                g.FillEllipse(Brushes.White, size - 29, size - 29, 28, 28);
                using (SolidBrush red = new SolidBrush(Color.FromArgb(0xdc, 0x26, 0x26))) g.FillEllipse(red, size - 26, size - 26, 22, 22);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        // уменьшение вдвое шаг за шагом — так края остаются ровными
        static Image ScaleDown(Image source, int target)
        {
            if (source.Width == target) return new Bitmap(source);
            int w = Math.Max(target, source.Width / 2);
            Bitmap bmp = new Bitmap(w, w, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, w, w));
            }
            if (w == target) return bmp;
            using (bmp) return ScaleDown(bmp, target);
        }

        static string Truncate(string s, int max)
        {
            if (s == null || s.Length <= max) return s ?? "";
            return s.Substring(0, max - 1) + "…";
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
        }
    }
}
