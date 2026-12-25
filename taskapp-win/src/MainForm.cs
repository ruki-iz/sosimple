// Окно программы Sosimple: встроенная страница в WebView2, крестик — в трей,
// напоминания страницы (мигающий заголовок) — в значок и уведомления Windows.
// Страница встраивается в exe ресурсом и при запуске распаковывается в
// %LOCALAPPDATA%\Sosimple\app\<хеш>\; адрес https://sosimple.local/index.html постоянный,
// поэтому хранилище страницы не теряется при обновлениях.
// Язык исходников — строго C# 5 (встроенный csc.exe из .NET Framework).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Sosimple
{
    public class MainForm : Form
    {
        internal const string Host = "sosimple.local";
        internal const string PageUrl = "https://" + Host + "/index.html";
        // как страница ходит в сеть (прокси) — класс Proxy.cs; окно настройки — SettingsForm.cs
        // что страница запрашивает рядом с собой: [ресурс в exe, имя файла]
        static readonly string[][] SideFiles =
        {
            new[] { "Sosimple.manifest", "manifest.webmanifest" },
            new[] { "Sosimple.icon192", "icon-192.png" },
            new[] { "Sosimple.icon512", "icon-512.png" },
            new[] { "Sosimple.app", "favicon.ico" }        // браузер сам спрашивает favicon.ico; пустышки не хватает
        };
        // Выполняется в странице раньше её собственных скриптов. Сервис-воркер программе
        // не нужен (страница встроена) — его регистрация тихо отклоняется. Наблюдатель
        // сообщает программе тему и язык: [data-theme] и lang у <html>, смена системной темы.
        const string StartScript = @"(function () {
    var fake = { register: function () { return Promise.reject(new Error('not used in the app')); },
        getRegistrations: function () { return Promise.resolve([]); },
        addEventListener: function () {}, removeEventListener: function () {} };
    try { Object.defineProperty(Navigator.prototype, 'serviceWorker', { configurable: true, get: function () { return fake; } }); } catch (e) {}
    function report() {
        try {
            if (window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage('state|' + (document.documentElement.getAttribute('data-theme') || '') + '|' + (document.documentElement.lang || ''));
            }
        } catch (e) {}
    }
    function watch() {
        try { new MutationObserver(report).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme', 'lang'] }); } catch (e) {}
        if (window.matchMedia) {
            var mq = window.matchMedia('(prefers-color-scheme: dark)');
            if (mq.addEventListener) { mq.addEventListener('change', function () { setTimeout(report, 300); }); }
        }
        window.addEventListener('load', function () { setTimeout(report, 50); setTimeout(report, 1500); });
        document.addEventListener('visibilitychange', report);
        report();
    }
    if (document.documentElement) { watch(); } else { document.addEventListener('DOMContentLoaded', watch); }
})();";
        const int DwmDarkModeAttribute = 20;      // DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 1809+)
        const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpFrameChanged = 0x0020;
        const string JsonStringPattern = "\"((?:[^\"\\\\]|\\\\.)*)\"";

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        readonly bool selftest, startHidden, sandbox;
        readonly string selftestLogPath;
        readonly string dataRoot;
        readonly WebView2 webView;
        readonly TrayIcon tray;
        readonly Config config;
        readonly System.Threading.Timer alertPump;       // следит за концом напоминания; не зависит от очереди сообщений
        readonly List<string> consoleErrors = new List<string>();
        readonly List<string> selftestMessages = new List<string>();
        readonly List<string> titleLog = new List<string>();
        DateTime processStart = DateTime.UtcNow;
        int alertTicks;
        Icon appIcon;
        bool exiting, shownHint, offscreen, titleBarDark;
        string lastAlertText, embeddedSha;
        DateTime lastAlertTick = DateTime.MinValue;
        Rectangle windowBounds;

        public int ExitCode { get; private set; }
        /// <summary>После закрытия окна запустить программу заново (сменился прокси — аргументы браузера читаются только при создании).</summary>
        public bool RestartRequested { get; private set; }
        /// <summary>Перезапуск в трей — окно было скрыто.</summary>
        public bool RestartHidden { get; private set; }

        public MainForm(bool startHidden, bool selftest, string selftestLog, string dataDir)
        {
            this.startHidden = startHidden;
            this.selftest = selftest;
            sandbox = !selftest && !string.IsNullOrEmpty(dataDir);     // изолированный прогон (тесты настоящей страницы)
            selftestLogPath = string.IsNullOrEmpty(selftestLog) ? null : selftestLog;
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            dataRoot = sandbox ? Path.GetFullPath(dataDir) : Path.Combine(local, selftest ? "Sosimple-selftest" : "Sosimple");
            Directory.CreateDirectory(dataRoot);
            config = new Config(Path.Combine(dataRoot, "settings.ini"));

            appIcon = LoadIcon("Sosimple.app");
            Text = "Задачи";
            Icon = appIcon;
            StartPosition = FormStartPosition.Manual;
            // Окно всегда рождается за пределами экрана: WebView2 надёжнее создаёт браузер у
            // показанного окна, а размер окончательно выясняется только по масштабу страницы.
            // На экран оно выезжает готовым (или сразу прячется в трей — старт с --background).
            offscreen = true;
            InitBounds();

            webView = new WebView2();
            webView.Dock = DockStyle.Fill;
            webView.DefaultBackgroundColor = Color.FromArgb(0xf0, 0xf2, 0xf5);
            Controls.Add(webView);

            tray = new TrayIcon(appIcon, LoadImage("Sosimple.icon512"), selftest ? "Sosimple.Selftest" : (sandbox ? "Sosimple.Sandbox" : "Sosimple"));
            tray.OpenRequested += delegate { ShowFromTray(); Activate(); };
            tray.SettingsRequested += delegate { OpenSettings(); };
            tray.ExitRequested += delegate { BeginExit(true); };

            alertPump = new System.Threading.Timer(
                delegate
                {
                    Interlocked.Increment(ref alertTicks);
                    try { if (!exiting && IsHandleCreated) BeginInvoke((Action)delegate { AlertWatch(); }); }
                    catch { }
                },
                null, Timeout.Infinite, 1000);

            Load += delegate { Init(); };
        }

        // ---------- положение окна ----------

        // Размер и положение хранятся в логических пикселях (масштаб 100 %), на экран
        // умножаются на масштаб экрана: иначе при 125–175 % окно выходит узким и страница обрезается.
        float scale = 1f;

        void InitBounds()
        {
            if (scale == 1f) scale = InitialScale();
            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            int w = config.GetInt("WindowW", 560), h = config.GetInt("WindowH", 860);
            int l = config.GetInt("WindowL", int.MinValue), t = config.GetInt("WindowT", int.MinValue);
            windowBounds = new Rectangle(l, t, w, h);
            if (l == int.MinValue || t == int.MinValue || !IsOnScreen(ToPhysical(windowBounds)))
            {
                w = Math.Min(w, (int)(work.Width / scale));
                h = Math.Min(h, (int)(work.Height / scale));
                windowBounds = new Rectangle(
                    (int)(work.Left / scale + (work.Width / scale - w) / 2),
                    (int)(work.Top / scale + Math.Max(0, (work.Height / scale - h) / 2)), w, h);
            }
            MinimumSize = new Size(S(380), S(480));
            Rectangle physical = ToPhysical(windowBounds);
            Bounds = offscreen ? new Rectangle(-20000, -20000, physical.Width, physical.Height) : physical;
        }

        static float InitialScale()
        {
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; } catch { return 1f; }
        }

        int S(int v) { return (int)Math.Round(v * scale); }

        Rectangle ToPhysical(Rectangle r)
        {
            return new Rectangle(S(r.X), S(r.Y), S(r.Width), S(r.Height));
        }

        // Истинный масштаб — у самой страницы (devicePixelRatio): WinForms в этой конфигурации
        // может считать, что экран 125 %, когда тот работает на 137,5 % (масштаб меняли без входа в систему).
        async Task RefreshScale()
        {
            try
            {
                if (webView.CoreWebView2 == null) return;
                string d = JsonAsString(await webView.CoreWebView2.ExecuteScriptAsync("window.devicePixelRatio"));
                double dpr;
                if (double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out dpr) && dpr > 0.5 && Math.Abs(dpr - scale) > 0.01)
                {
                    scale = (float)dpr;
                    InitBounds();
                }
            }
            catch { }
        }

        // окно переехало на экран с другим масштабом: логический размер сохраняется
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (!e.Cancel) { Task pending = RefreshScale(); }
        }

        void SaveBounds()
        {
            if (offscreen || WindowState != FormWindowState.Normal) return;
            windowBounds = new Rectangle((int)Math.Round(Bounds.X / scale), (int)Math.Round(Bounds.Y / scale),
                (int)Math.Round(Bounds.Width / scale), (int)Math.Round(Bounds.Height / scale));
            config.SetInt("WindowL", windowBounds.X);
            config.SetInt("WindowT", windowBounds.Y);
            config.SetInt("WindowW", windowBounds.Width);
            config.SetInt("WindowH", windowBounds.Height);
        }

        // окно должно попадать на один из экранов (экран могли отключить)
        static bool IsOnScreen(Rectangle r)
        {
            long visible = 0;
            foreach (Screen s in Screen.AllScreens)
            {
                Rectangle i = Rectangle.Intersect(r, s.WorkingArea);
                if (!i.IsEmpty) visible += (long)i.Width * i.Height;
            }
            return visible >= (long)r.Width * r.Height * 2 / 3;
        }

        // ---------- показать / скрыть / выйти ----------

        const int WmSysCommand = 0x0112, ScClose = 0xF060, WmCloseMsg = 0x0010;
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        DateTime systemCloseAt = DateTime.MinValue;

        // Крестик, Alt+F4 и «Закрыть» в меню окна приходят системной командой SC_CLOSE — её
        // запоминаем. Внешнее закрытие (диспетчер задач, чужой процесс) приходит без неё —
        // это выход. На CloseReason полагаться нельзя: Windows помечает одно и то же внешнее
        // закрытие то как UserClosing, то как TaskManagerClosing.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmSysCommand && (m.WParam.ToInt64() & 0xFFF0) == ScClose) systemCloseAt = DateTime.UtcNow;
            base.WndProc(ref m);
        }

        bool SystemClose
        {
            get { return (DateTime.UtcNow - systemCloseAt).TotalMilliseconds < 1000; }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting)
            {
                if (e.CloseReason != CloseReason.WindowsShutDown && SystemClose)
                {
                    Trace.Line("закрытие крестиком (CloseReason=" + e.CloseReason + ") -> в трей");
                    systemCloseAt = DateTime.MinValue;      // метка одноразовая: следующее закрытие без команды — выход
                    // крестик не закрывает программу, а убирает окно в трей
                    e.Cancel = true;
                    HideToTray(true);
                    return;
                }
                Trace.Line("выход через закрытие: " + e.CloseReason);
                // внешняя команда на закрытие или завершение Windows: дать странице сохранить
                // правку и сбросить очередь синхронизации
                exiting = true;
                alertPump.Change(Timeout.Infinite, Timeout.Infinite);
                tray.HideIcon();
                SaveBounds();
                DispatchPagehide(true);
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Trace.Line("форма закрыта: " + e.CloseReason + ", стек=" + Environment.StackTrace);
            base.OnFormClosed(e);
        }

        public void HideToTray(bool withHint)
        {
            if (exiting) return;
            SaveBounds();
            Trace.Line("скрытие в трей: подсказка=" + withHint);
            tray.ShowIcon(withHint && !shownHint);
            shownHint = true;
            // контроль WebView2 не узнаёт о скрытии родителя сам; странице нужно «hidden» —
            // как у фоновой вкладки (сброс очереди синхронизации, экономия ресурсов).
            // Пока окно ещё показано: у уже скрытого родителя Visible и так false, записи нет
            SetWebViewVisible(false);
            Hide();
            Trace.Line("скрыто: Visible=" + Visible + ", значок=" + tray.IconVisible);
        }

        public void ShowFromTray()
        {
            if (exiting) return;
            tray.HideIcon();
            if (offscreen && !selftest)
            {
                offscreen = false;
                Bounds = ToPhysical(windowBounds);
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            SetWebViewVisible(true);
        }

        // Окно «Настройки» из меню значка. Сменённый прокси действует только после перезапуска —
        // программа перезапускается сама: Program стартует новый экземпляр, когда освободится мьютекс.
        void OpenSettings()
        {
            if (exiting) return;
            using (SettingsForm f = new SettingsForm(config, tray.Language, scale, appIcon))
            {
                Trace.Line("настройки: окно открыто");
                DialogResult r = f.ShowDialog(this);
                Trace.Line("настройки: закрыто, результат=" + r + ", прокси изменён=" + f.ProxyChanged);
                if (r != DialogResult.OK || !f.ProxyChanged) return;
                RestartRequested = true;
                RestartHidden = !Visible;
                BeginExit(true);
            }
        }

        // Пока окно ещё показано: у уже скрытого родителя Visible и так false, и записи не происходит
        void SetWebViewVisible(bool visible)
        {
            try { webView.Visible = visible; } catch { }
        }

        async void BeginExit(bool fromMenu)
        {
            Trace.Line("выход: fromMenu=" + fromMenu + ", стек=" + Environment.StackTrace);
            if (exiting) return;
            exiting = true;
            alertPump.Change(Timeout.Infinite, Timeout.Infinite);
            tray.HideIcon();
            SaveBounds();
            try
            {
                if (webView.CoreWebView2 != null)
                {
                    await webView.CoreWebView2.ExecuteScriptAsync("window.dispatchEvent(new Event('pagehide'));");
                    await Task.Delay(900);      // очередь синхронизации успевает уйти
                }
            }
            catch { }
            // перед перезапуском дождаться выхода процесса браузера: новый экземпляр иначе цепляется
            // к старому — а аргументы (прокси) у того прежние
            int browserPid = 0;
            if (RestartRequested) { try { browserPid = (int)webView.CoreWebView2.BrowserProcessId; } catch { } }
            try { webView.Dispose(); } catch { }
            if (browserPid != 0)
            {
                DateTime until = DateTime.UtcNow.AddSeconds(15);
                bool exited = false;
                try
                {
                    using (Process browser = Process.GetProcessById(browserPid))
                    {
                        while (!(exited = browser.HasExited) && DateTime.UtcNow < until) Thread.Sleep(100);
                    }
                }
                catch { exited = true; }
                Trace.Line("перезапуск: процесс браузера " + (exited ? "завершён" : "не завершился за 15 с"));
            }
            Close();
        }

        void DispatchPagehide(bool wait)
        {
            try
            {
                if (webView.CoreWebView2 == null) return;
                Task t = webView.CoreWebView2.ExecuteScriptAsync("window.dispatchEvent(new Event('pagehide'));");
                if (!wait) return;
                DateTime until = DateTime.UtcNow.AddMilliseconds(700);
                while (!t.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(15); }
            }
            catch { }
        }

        // ---------- браузер ----------

        async void Init()
        {
            try
            {
                string pageDir = ExtractFiles();
                // прокси — из настроек; неверный адрес (правили файл руками) не должен оставить без сети — берём адрес по умолчанию
                string proxyAddress = config.GetString(Proxy.AddressKey, Proxy.DefaultAddress);
                string proxyError;
                string proxyArg = Proxy.ArgumentFor(config.GetInt(Proxy.EnabledKey, 1) != 0, proxyAddress, out proxyError);
                if (proxyError != null)
                {
                    Trace.Line("прокси: адрес из настроек не читается («" + proxyAddress + "») — взят " + Proxy.DefaultAddress);
                    proxyArg = Proxy.ArgumentFor(true, Proxy.DefaultAddress, out proxyError);
                }
                CoreWebView2EnvironmentOptions options = new CoreWebView2EnvironmentOptions();
                options.AdditionalBrowserArguments = proxyArg;
                Trace.Line(proxyArg.Length == 0 ? "прокси: выключен"
                    : "прокси: включён, адрес " + config.GetString(Proxy.AddressKey, Proxy.DefaultAddress) + " (хосты Google через прокси, Firestore и остальное — напрямую)");
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataRoot, "WebView2"), options);
                await webView.EnsureCoreWebView2Async(env);
                await RefreshScale();
                CoreWebView2 core = webView.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = true;
                core.Settings.AreBrowserAcceleratorKeysEnabled = true;
                core.Settings.AreDefaultScriptDialogsEnabled = true;
                core.Settings.IsWebMessageEnabled = true;
                core.SetVirtualHostNameToFolderMapping(Host, pageDir, CoreWebView2HostResourceAccessKind.DenyCors);
                // чего в программе нет (favicon и т. п.) — пустым ответом, без ошибки в консоли
                core.AddWebResourceRequestedFilter("https://" + Host + "/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e)
                {
                    string p = new Uri(e.Request.Uri).AbsolutePath;
                    if (p != "/index.html" && p != "/manifest.webmanifest" && p != "/icon-192.png" && p != "/icon-512.png" && p != "/favicon.ico")
                        e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(new byte[0]), 204, "No Content", "");
                };
                core.DocumentTitleChanged += delegate { OnTitle(core.DocumentTitle); };
                core.WebMessageReceived += delegate(object sender, CoreWebView2WebMessageReceivedEventArgs e) { OnWebMessage(e); };
                // ошибки страницы — через протокол отладки (у этого SDK событие консоли есть только у контрола и без уровня)
                core.GetDevToolsProtocolEventReceiver("Log.entryAdded").DevToolsProtocolEventReceived += delegate(object sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
                {
                    string p = e.ParameterObjectAsJson ?? "";
                    if (p.IndexOf("\"level\":\"error\"", StringComparison.Ordinal) < 0) return;
                    Match text = Regex.Match(p, "\"text\":" + JsonStringPattern);
                    Match url = Regex.Match(p, "\"url\":" + JsonStringPattern);
                    consoleErrors.Add((text.Success ? JsonAsString("\"" + text.Groups[1].Value + "\"") : p) + (url.Success ? " <" + JsonAsString("\"" + url.Groups[1].Value + "\"") + ">" : ""));
                };
                core.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs e) { consoleErrors.Add("browser process failed: " + e.ProcessFailedKind); };
                core.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs e)
                {
                    // уход со страницы приложения — во внешний браузер
                    if (!string.IsNullOrEmpty(e.Uri) && e.Uri.IndexOf("https://" + Host + "/", StringComparison.OrdinalIgnoreCase) != 0)
                    {
                        e.Cancel = true;
                        OpenExternal(e.Uri);
                    }
                };
                core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e)
                {
                    // всплывающее окно входа Google должно остаться внутри программы; остальное — в браузер
                    if (string.IsNullOrEmpty(e.Uri) || e.Uri.IndexOf("/__/auth/", StringComparison.Ordinal) < 0)
                    {
                        e.Handled = true;
                        OpenExternal(e.Uri);
                    }
                };
                await core.AddScriptToExecuteOnDocumentCreatedAsync(StartScript);
                await core.CallDevToolsProtocolMethodAsync("Log.enable", "{}");
                core.Navigate(PageUrl);
                alertPump.Change(1000, 1000);
                Trace.Line("инициализация: браузер готов");
                if (!selftest)
                {
                    if (startHidden) HideToTray(false);
                    else ShowFromTray();          // на экран окно попадает уже нужного размера
                }
                // стенд: в изолированном прогоне открыть окно настроек сразу (SOSIMPLE_TEST_OPEN_SETTINGS=1)
                if (sandbox && Environment.GetEnvironmentVariable("SOSIMPLE_TEST_OPEN_SETTINGS") == "1") OpenSettings();
                if (selftest) await SelftestAsync();
            }
            catch (Exception ex)
            {
                if (selftest)
                {
                    WriteSelftestLog(DefaultLogPath(), 1, new List<string[]> { new[] { "init", "0", ex.Message } });
                    ExitCode = 1;
                }
                else
                {
                    MessageBox.Show("Не удалось запустить встроенный браузер (WebView2).\n\n" + ex.Message,
                        "Задачи", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    ExitCode = 1;
                }
                exiting = true;
                tray.HideIcon();
                Close();
            }
        }

        void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
        {
            string msg;
            try { msg = e.TryGetWebMessageAsString(); } catch { return; }
            if (string.IsNullOrEmpty(msg)) return;
            if (msg.StartsWith("state|", StringComparison.Ordinal))
            {
                string[] p = msg.Split('|');
                ApplyTitleBarTheme(p.Length > 1 && p[1] == "dark");
                if (p.Length > 2) tray.SetLanguage(p[2]);
            }
            else if (msg.StartsWith("selftest|", StringComparison.Ordinal))
            {
                selftestMessages.Add(msg);
            }
        }

        void ApplyTitleBarTheme(bool dark)
        {
            if (titleBarDark == dark) return;
            titleBarDark = dark;
            try
            {
                int v = dark ? 1 : 0;
                DwmSetWindowAttribute(Handle, DwmDarkModeAttribute, ref v, 4);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
            catch { }
        }

        // ---------- напоминания: страница мигает заголовком ----------

        void OnTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return;
            if (selftest) titleLog.Add(((int)(DateTime.UtcNow - processStart).TotalMilliseconds) + "ms " + title);
            Text = title;
            // «⏰ …» — порог дедлайна или наступивший повтор, «⚠️ …» — просрочено
            if (title.StartsWith("\u23F0") || title.StartsWith("\u26A0"))
            {
                lastAlertText = title;
                lastAlertTick = DateTime.UtcNow;
                tray.SetAlert(title, !Visible);
            }
        }

        void AlertWatch()
        {
            // Окно показано: страница мигает заголовком раз в секунду — нет ни одного «⏰»
            // дольше 3,5 с, значит напоминание прошло. Окно скрыто: Chromium душит таймеры
            // скрытой страницы до раза в минуту (замер: первая минута 1 Гц, дальше 60 с), и
            // заголовок переключается лишь раз в минуту — держим напоминание дольше.
            double limit = Visible ? 3500 : 150000;
            if (lastAlertText != null && (DateTime.UtcNow - lastAlertTick).TotalMilliseconds > limit)
            {
                lastAlertText = null;
                tray.SetAlert(null, false);
            }
        }

        // ---------- страница и файлы рядом с ней ----------

        string ExtractFiles()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            byte[] page = ReadResource(asm, "Sosimple.index");
            string hash;
            using (SHA1 sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(page);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                hash = sb.ToString();
            }
            embeddedSha = hash;
            string dir = Path.Combine(dataRoot, "app", hash.Substring(0, 10));
            Directory.CreateDirectory(dir);
            WriteIfDifferent(Path.Combine(dir, "index.html"), page);
            foreach (string[] f in SideFiles) WriteIfDifferent(Path.Combine(dir, f[1]), ReadResource(asm, f[0]));
            // распакованные прошлые версии страницы больше не нужны
            string apps = Path.Combine(dataRoot, "app");
            foreach (string d in Directory.GetDirectories(apps))
            {
                if (string.Equals(Path.GetFullPath(d), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(d, true); } catch { }
            }
            return dir;
        }

        static byte[] ReadResource(Assembly asm, string name)
        {
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s == null) throw new Exception("в exe нет встроенного ресурса " + name);
                byte[] data = new byte[s.Length];
                int read = 0;
                while (read < data.Length)
                {
                    int n = s.Read(data, read, data.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                return data;
            }
        }

        static void WriteIfDifferent(string path, byte[] data)
        {
            FileInfo fi = new FileInfo(path);
            if (fi.Exists && fi.Length == data.Length) return;
            File.WriteAllBytes(path, data);
        }

        static Icon LoadIcon(string name)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) throw new Exception("в exe нет встроенного ресурса " + name);
                return new Icon(s);
            }
        }

        // копия картинки: GDI+ читает поток лениво, поток нельзя закрывать, пока картинка жива
        static Image LoadImage(string name)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (Bitmap loaded = new Bitmap(s))
            {
                return new Bitmap(loaded);
            }
        }

        void OpenExternal(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }

        // ---------- самопроверка (--selftest): две фазы — хранилище проверяется между запусками ----------

        string DefaultLogPath()
        {
            return Path.Combine(Path.GetDirectoryName(dataRoot), "Sosimple-selftest.json");
        }

        // результат ExecuteScriptAsync — JSON-литерал; строкам возвращается их значение,
        // true/false/null — словами "true"/"false"/null
        async Task<string> EvalString(string expr)
        {
            return JsonAsString(await webView.CoreWebView2.ExecuteScriptAsync(expr));
        }

        async Task<string> WaitVisibility(string wanted)
        {
            string vis = null;
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(250);
                vis = await EvalString("document.visibilityState");
                if (vis == wanted) break;
            }
            return vis;
        }

        async Task SelftestAsync()
        {
            string phaseFile = Path.Combine(dataRoot, "phase2");
            bool phase2 = File.Exists(phaseFile);
            List<string[]> log = new List<string[]>();
            Action<string, bool, string> check = delegate(string name, bool ok, string detail)
            {
                log.Add(new string[] { name, ok ? "1" : "0", detail ?? "" });
            };
            DateTime t0 = DateTime.UtcNow;
            try
            {
                const string readyExpr = "document.readyState === 'complete' && !!document.getElementById('taskInput') && !!document.getElementById('tasksBlocks')";
                bool ready = false;
                for (int i = 0; i < 300 && !ready; i++)
                {
                    try { ready = await EvalString(readyExpr) == "true"; } catch { }
                    if (!ready) await Task.Delay(100);
                }
                await Task.Delay(1500);      // дать странице договорить инициализацию
                check("ready", ready, ((int)(DateTime.UtcNow - t0).TotalMilliseconds) + " ms");

                string title = await EvalString("document.title");
                string href = await EvalString("location.href");
                string lang = await EvalString("document.documentElement.lang");
                string theme = await EvalString("document.documentElement.getAttribute('data-theme')");
                string native = await EvalString("typeof window.AppNative");
                string phone = await EvalString("(function () { var e = document.getElementById('phoneSection'); return e ? getComputedStyle(e).display : 'none'; })()");
                string marker = await EvalString("localStorage.getItem('__sosimple_selftest')");
                bool secure = await EvalString("window.isSecureContext") == "true";
                string vis = await EvalString("document.visibilityState");
                check("url", href == PageUrl, href);
                check("title", title.IndexOf("Мои задачи", StringComparison.Ordinal) >= 0 || title.IndexOf("My Tasks", StringComparison.Ordinal) >= 0, title);
                check("lang", lang == "ru" || lang == "en", lang);
                check("theme", theme == "light" || theme == "dark", theme);
                check("no-bridge", native == "undefined", "typeof AppNative = " + native);
                check("phone-section-hidden", phone == "none", "display = " + phone);
                check("secure-context", secure, "isSecureContext");
                check("visible-at-start", vis == "visible", "visibilityState = " + vis);

                if (phase2) check("storage-persist", marker == "yes", "marker = " + marker);
                else
                {
                    await EvalString("localStorage.setItem('__sosimple_selftest', 'yes')");
                    File.WriteAllText(phaseFile, "1");
                    check("storage-write", true, "marker set");
                }

                // окно -> трей -> окно
                HideToTray(false);
                check("hide", !Visible, "Visible = " + Visible);
                check("tray-on-hide", tray.IconVisible, "IconVisible = " + tray.IconVisible);
                vis = await WaitVisibility("hidden");
                check("page-hidden", vis == "hidden", "visibilityState = " + vis);
                ShowFromTray();
                check("show", Visible, "Visible = " + Visible);
                check("tray-on-show", !tray.IconVisible, "IconVisible = " + tray.IconVisible);
                vis = await WaitVisibility("visible");
                check("page-visible", vis == "visible", "visibilityState = " + vis);

                // автозапуск — на тестовом значении реестра, настоящее не трогается
                tray.SetAutostart(true);
                check("autostart-on", tray.GetAutostart() && tray.AutostartValue == tray.AutostartCommand, tray.AutostartValue);
                tray.SetAutostart(false);
                check("autostart-off", !tray.GetAutostart() && tray.AutostartValue == null, "value = " + (tray.AutostartValue ?? "null"));

                // напоминание при показанном окне (значок убран — уведомления на экране не будет):
                // страница мигает раз в секунду, через 3,5 с без «⏰» напоминание гаснет
                ShowFromTray();
                tray.HideIcon();
                titleLog.Clear();
                OnTitle("\u23F0 Тест напоминания");
                check("alert", tray.AlertShown && tray.Tooltip.IndexOf("\u23F0", StringComparison.Ordinal) == 0, tray.Tooltip);
                int ticksBefore = alertTicks;
                await Task.Delay(4300);
                string titles = string.Join(" | ", titleLog.ToArray());
                check("alert-over", !tray.AlertShown && tray.Tooltip == "Задачи",
                    "tooltip = " + tray.Tooltip + "; ticks while waiting = " + (alertTicks - ticksBefore) + "; titles = " + titles);

                // при скрытом окне Chromium переключает заголовок лишь раз в минуту — напоминание держится
                HideToTray(false);
                tray.HideIcon();
                OnTitle("\u23F0 Тест напоминания 2");
                await Task.Delay(6000);
                check("alert-holds-hidden", tray.AlertShown && tray.Tooltip.IndexOf("\u23F0", StringComparison.Ordinal) == 0, tray.Tooltip);
                ShowFromTray();
                tray.HideIcon();

                // тема и язык дошли от страницы
                check("theme-reported", titleBarDark == (theme == "dark"), "titleBarDark = " + titleBarDark + ", data-theme = " + theme);
                check("lang-reported", tray.Language == lang, "menu lang = " + tray.Language);
                // меню значка: подписи и порядок, язык переключается и возвращается
                string menuRu = string.Join(" / ", tray.MenuTexts());
                tray.SetLanguage("en");
                string menuEn = string.Join(" / ", tray.MenuTexts());
                tray.SetLanguage(lang);
                check("tray-menu", menuRu == "Открыть / Настройки… / Запускать вместе с Windows / Выйти" && menuEn == "Open / Settings… / Start with Windows / Exit" && tray.Language == lang,
                    menuRu + " | " + menuEn);
                // окно не уже колонки страницы (при масштабе экрана 125–175 %): в CSS-пикселях ≥ 520
                int cssWidth;
                int.TryParse(await EvalString("innerWidth"), out cssWidth);
                check("viewport-width", cssWidth >= 520, "innerWidth = " + cssWidth + ", dpr = " + await EvalString("devicePixelRatio"));

                // правило прокси — без сети: PAC-сценарий это JS-функция, прогоняется в самой странице
                const string socks = "SOCKS5 127.0.0.1:9150; DIRECT";
                string pac = await EvalString("(function () { var dnsDomainIs = function (h, d) { return h.length >= d.length && h.substring(h.length - d.length) === d; }; " + Proxy.PacFor("socks5", Proxy.DefaultAddress) +
                    " return [FindProxyForURL('', 'identitytoolkit.googleapis.com'), FindProxyForURL('', 'firestore.googleapis.com'), FindProxyForURL('', 'www.gstatic.com'), FindProxyForURL('', 'accounts.google.com'), FindProxyForURL('', 'ruki-iz.github.io')].join('|'); })()");
                check("proxy-pac-rule", pac == socks + "|DIRECT|" + socks + "|" + socks + "|DIRECT", pac);

                // аргумент браузера из настроек: выключенный прокси — пусто, неверный адрес не проходит
                string pe;
                string aDefault = Proxy.ArgumentFor(true, Proxy.DefaultAddress, out pe);
                string aCustom = Proxy.ArgumentFor(true, "http://127.0.0.1:8080", out pe);
                string aOff = Proxy.ArgumentFor(false, Proxy.DefaultAddress, out pe);
                string aBad = Proxy.ArgumentFor(true, "127.0.0.1:notaport", out pe);
                check("proxy-argument", pe == "bad address: 127.0.0.1:notaport" && aBad == "" && aOff == "" && aCustom != aDefault &&
                    aDefault.StartsWith("--proxy-pac-url=data:application/x-ns-proxy-autoconfig;base64,", StringComparison.Ordinal),
                    "off='" + aOff + "', bad='" + aBad + "', error='" + pe + "'");

                // внутри аргумента — ровно PAC с нужным типом прокси (HTTP-прокси в PAC называется PROXY)
                string customPac = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(aCustom.Substring(aCustom.LastIndexOf(',') + 1)));
                int tail = customPac.IndexOf("))return", StringComparison.Ordinal);
                check("proxy-pac-custom", customPac == Proxy.PacFor("http", "127.0.0.1:8080") && tail >= 0, tail >= 0 ? customPac.Substring(tail) : customPac);

                // чтение адреса: «хост:порт» — SOCKS5, явные схемы, регистр, IPv6 в скобках, равенство; мусор не проходит
                string sc, hp;
                bool norm = Proxy.TryNormalize(" 127.0.0.1:9150 ", out sc, out hp) && sc == "socks5" && hp == "127.0.0.1:9150"
                    && Proxy.TryNormalize("SOCKS5://LocalHost:9150", out sc, out hp) && sc == "socks5" && hp == "localhost:9150"
                    && Proxy.TryNormalize("https://proxy.example.com:3128", out sc, out hp) && sc == "https" && hp == "proxy.example.com:3128"
                    && Proxy.TryNormalize("[::1]:1080", out sc, out hp) && hp == "[::1]:1080"
                    && Proxy.SameAddress("socks5://127.0.0.1:9150", "127.0.0.1:9150") && !Proxy.SameAddress("127.0.0.1:9150", "127.0.0.1:9151")
                    && !Proxy.TryNormalize("127.0.0.1", out sc, out hp) && !Proxy.TryNormalize("127.0.0.1:0", out sc, out hp)
                    && !Proxy.TryNormalize("127.0.0.1:70000", out sc, out hp) && !Proxy.TryNormalize("ftp://127.0.0.1:21", out sc, out hp)
                    && !Proxy.TryNormalize("127.0.0.1:9150; DIRECT", out sc, out hp) && !Proxy.TryNormalize("", out sc, out hp);
                check("proxy-address-parsing", norm, "forms «host:port», socks5://, http(s)://, IPv6, equality; rejected: no port, 0, 70000, ftp://, PAC tail, empty");

                // окно настроек — без показа: логика «Сохранить» (профиль самопроверки; в конце — значения по умолчанию)
                bool sfStart, sfKeptOpen, sfSaved, sfReopened, sfOff, sfRestored;
                using (SettingsForm sf = new SettingsForm(config, tray.Language, scale, appIcon))
                {
                    sfStart = sf.ProxyEnabled && sf.AddressText == Proxy.DefaultAddress;
                    sf.AddressText = "127.0.0.1:abc";
                    sf.ClickOk();
                    sfKeptOpen = sf.ErrorShown && config.GetInt(Proxy.EnabledKey, 1) == 1;
                    sf.AddressText = "http://127.0.0.1:8080";
                    sf.ClickOk();
                    sfSaved = sf.ProxyChanged && config.GetInt(Proxy.EnabledKey, 1) == 1 && config.GetString(Proxy.AddressKey, "") == "http://127.0.0.1:8080";
                }
                using (SettingsForm sf = new SettingsForm(config, tray.Language, scale, appIcon))
                {
                    sfReopened = sf.AddressText == "http://127.0.0.1:8080" && sf.ProxyEnabled;
                    sf.SetProxyEnabled(false);
                    sf.ClickOk();
                    sfOff = sf.ProxyChanged && config.GetInt(Proxy.EnabledKey, 1) == 0 && config.GetString(Proxy.AddressKey, "") == "http://127.0.0.1:8080";
                }
                using (SettingsForm sf = new SettingsForm(config, tray.Language, scale, appIcon))
                {
                    sf.AddressText = Proxy.DefaultAddress;
                    sf.ClickOk();     // галочка была выключена — сначала включится адрес, программа остаётся выключенной
                    bool unchangedWhileOff = !sf.ProxyChanged && config.GetInt(Proxy.EnabledKey, 1) == 0;
                    sf.SetProxyEnabled(true);
                    sf.ClickOk();
                    sfRestored = unchangedWhileOff && sf.ProxyChanged && config.GetInt(Proxy.EnabledKey, 1) == 1 && config.GetString(Proxy.AddressKey, "") == Proxy.DefaultAddress;
                }
                check("settings-form-logic", sfStart && sfKeptOpen && sfSaved && sfReopened && sfOff && sfRestored,
                    "start=" + sfStart + ", bad address keeps open=" + sfKeptOpen + ", saved=" + sfSaved + ", reopened=" + sfReopened + ", off keeps address=" + sfOff + ", restored=" + sfRestored);

                // настоящий крестик: системная команда закрытия -> в трей, процесс живёт
                ShowFromTray();
                await Task.Delay(300);
                PostMessage(Handle, WmSysCommand, (IntPtr)ScClose, IntPtr.Zero);
                for (int i = 0; i < 40 && Visible; i++) await Task.Delay(100);
                check("close-button-to-tray", !Visible && !exiting && tray.IconVisible, "Visible = " + Visible + ", exiting = " + exiting);

                // выход: страница получает pagehide
                await EvalString("window.addEventListener('pagehide', function () { window.chrome.webview.postMessage('selftest|pagehide'); })");
                await EvalString("window.dispatchEvent(new Event('pagehide'))");
                await Task.Delay(300);
                check("pagehide", selftestMessages.Count > 0, selftestMessages.Count + " message(s)");
                check("console-errors", consoleErrors.Count == 0, consoleErrors.Count > 0 ? consoleErrors[0] : "0");
            }
            catch (Exception ex)
            {
                check("exception", false, ex.Message);
            }
            bool allOk = true;
            foreach (string[] r in log) if (r[1] == "0") allOk = false;
            tray.HideIcon();
            WriteSelftestLog(DefaultLogPath(), phase2 ? 2 : 1, log);
            if (phase2)
            {
                // прибрать за самопроверкой
                try { webView.Dispose(); } catch { }
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(500);
                    try { Directory.Delete(dataRoot, true); break; } catch { }
                }
            }
            ExitCode = allOk ? 0 : 1;
            // конец самопроверки — внешнее закрытие (как диспетчер задач): программа должна завершиться
            systemCloseAt = DateTime.MinValue;
            PostMessage(Handle, WmCloseMsg, IntPtr.Zero, IntPtr.Zero);
        }

        void WriteSelftestLog(string path, int phase, List<string[]> log)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\n  \"phase\": " + phase + ",\n");
            sb.Append("  \"page_sha1\": \"" + (embeddedSha ?? "") + "\",\n");
            sb.Append("  \"checks\": [\n");
            for (int i = 0; i < log.Count; i++)
                sb.Append("    [\"" + Json(log[i][0]) + "\", " + (log[i][1] == "1" ? "true" : "false") + ", \"" + Json(log[i][2]) + "\"]" + (i < log.Count - 1 ? "," : "") + "\n");
            sb.Append("  ]\n}\n");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
        }

        static string Json(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string JsonAsString(string json)
        {
            if (string.IsNullOrEmpty(json) || json == "null") return null;
            if (json == "true" || json == "false" || json[0] != '"') return json;
            StringBuilder sb = new StringBuilder();
            for (int i = 1; i < json.Length - 1; i++)
            {
                char c = json[i];
                if (c != '\\') { sb.Append(c); continue; }
                char n = json[++i];
                switch (n)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    default:
                        if (n == 'u') { sb.Append((char)Convert.ToInt32(json.Substring(i + 1, 4), 16)); i += 4; }
                        else sb.Append(n);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
