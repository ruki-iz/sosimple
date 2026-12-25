// Sosimple — обёртка страницы index.html для Windows: окно + значок в области уведомлений.
// Точка входа: один экземпляр (повторный запуск показывает уже открытое окно).
// Меню значка: Открыть / Настройки (прокси; после смены программа перезапускается) / Запускать вместе с Windows / Выйти.
// Ключи:
//   --background      старт свернутым в трей (автозапуск с Windows)
//   --selftest [лог]  самопроверка без видимого окна; результат — JSON, код возврата 0/1
// Среда:
//   SOSIMPLE_TRACE=1     след событий программы в %LOCALAPPDATA%\Sosimple-trace.log
//   SOSIMPLE_DATA_DIR=…  изолированный прогон (тесты настоящей страницы): своя папка данных,
//                        свои мьютекс/событие/значение автозапуска — экземпляру пользователя не мешает
// Язык исходников — строго C# 5 (встроенный csc.exe из .NET Framework).
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Sosimple
{
    internal static class Program
    {
        const string MutexName = "Local\\Sosimple.Single";
        const string ShowEventName = "Local\\Sosimple.Show";

        [STAThread]
        private static int Main(string[] args)
        {
            bool selftest = IndexOf(args, "--selftest") >= 0;
            bool background = IndexOf(args, "--background") >= 0;
            Trace.Line("старт: selftest=" + selftest + " background=" + background);

            string dataDir = Environment.GetEnvironmentVariable("SOSIMPLE_DATA_DIR");
            if (string.IsNullOrWhiteSpace(dataDir)) dataDir = null;
            string suffix = selftest ? ".Selftest" : (dataDir != null ? ".Sandbox" : "");

            int exitCode = 0;
            bool restart = false, restartHidden = false;
            bool created;
            using (Mutex mutex = new Mutex(true, MutexName + suffix, out created))
            {
                if (!created)
                {
                    // уже запущено: просим первый экземпляр показать окно.
                    // Право вывести окно на передний план — у второго экземпляра (его запустили с экрана);
                    // передаём его первому, иначе окно лишь мигнёт кнопкой на панели задач.
                    Trace.Line("второй экземпляр: просим показать окно");
                    using (Process me = Process.GetCurrentProcess())
                    {
                        foreach (Process other in Process.GetProcessesByName(me.ProcessName))
                        {
                            using (other) { if (other.Id != me.Id) AllowSetForegroundWindow(other.Id); }
                        }
                    }
                    EventWaitHandle ev;
                    if (EventWaitHandle.TryOpenExisting(ShowEventName + suffix, out ev)) { using (ev) ev.Set(); }
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // непойманные исключения — в след (иначе о них никто не узнает)
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { Trace.Line("ИСКЛЮЧЕНИЕ в интерфейсном потоке: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e) { Trace.Line("ИСКЛЮЧЕНИЕ: " + e.ExceptionObject); };
                TaskScheduler.UnobservedTaskException += delegate(object sender, UnobservedTaskExceptionEventArgs e) { Trace.Line("ИСКЛЮЧЕНИЕ в задаче: " + e.Exception); e.SetObserved(); };
                using (MainForm form = new MainForm(background, selftest, Value(args, "--selftest"), dataDir))
                {
                    if (!selftest)
                    {
                        // второй экземпляр сигналит этим событием
                            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName + suffix))
                        {
                            Thread waiter = new Thread(delegate()
                            {
                                while (show.WaitOne())
                                {
                                    try { form.BeginInvoke((Action)delegate { form.ShowFromTray(); form.Activate(); }); }
                                    catch (Exception ex) { Trace.Line("показ по второму запуску не удался: " + ex.Message); }
                                }
                            });
                            waiter.IsBackground = true;
                            waiter.Start();
                            Application.Run(form);
                        }
                    }
                    else
                    {
                        Application.Run(form);
                    }
                    Trace.Line("цикл сообщений завершён, код " + form.ExitCode + ", перезапуск=" + form.RestartRequested);
                    restart = form.RestartRequested;
                    restartHidden = form.RestartHidden;
                    exitCode = form.ExitCode;
                }
            }
            // Перезапуск (сменился прокси в настройках) — когда мьютекс уже освобождён: новый экземпляр
            // станет единственным. Ключ --background возвращает программу в трей, если окно было скрыто.
            if (restart)
            {
                try
                {
                    Trace.Line("перезапуск: старт нового экземпляра (скрыто=" + restartHidden + ")");
                    Process.Start(new ProcessStartInfo(Application.ExecutablePath, restartHidden ? "--background" : "") { UseShellExecute = false });
                }
                catch (Exception ex) { Trace.Line("перезапуск не удался: " + ex.Message); }
            }
            return exitCode;
        }

        static int IndexOf(string[] args, string name)
        {
            for (int i = 0; i < args.Length; i++) if (args[i] == name) return i;
            return -1;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);

        // значение ключа; "" — ключ есть, значения нет; null — ключа нет
        static string Value(string[] args, string name)
        {
            int i = IndexOf(args, name);
            if (i < 0) return null;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) return args[i + 1];
            return "";
        }
    }
}
