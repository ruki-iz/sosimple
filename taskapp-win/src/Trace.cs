// След диагностики: включается переменной среды SOSIMPLE_TRACE=1,
// пишется в %LOCALAPPDATA%\Sosimple-trace.log. Без флага не делает ничего.
using System;
using System.IO;

namespace Sosimple
{
    internal static class Trace
    {
        const string LogPath = "%LOCALAPPDATA%\\Sosimple-trace.log";

        public static void Line(string text)
        {
            try
            {
                if (Environment.GetEnvironmentVariable("SOSIMPLE_TRACE") != "1") return;
                File.AppendAllText(Environment.ExpandEnvironmentVariables(LogPath), DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\r\n");
            }
            catch { }
        }
    }
}
