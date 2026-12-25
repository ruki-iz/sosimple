// Прокси для страницы. Сеть этого ПК не пропускает напрямую серверы входа Google (весь *.googleapis.com,
// кроме Firestore, и часть адресов gstatic), а Tor Browser слушает 127.0.0.1:9150: хосты Google уходят
// через прокси, обмен задачами Firestore (доступен напрямую и быстр) и всё остальное — напрямую.
// «; DIRECT» после прокси — откат на прямое соединение, если прокси не отвечает.
// Правило — PAC-сценарий (обычная JS-функция), браузеру передаётся data:-ссылкой в base64.
// Адрес и включённость читаются из settings.ini (ProxyEnabled, Proxy); без записи — включён, 127.0.0.1:9150.
using System;
using System.Globalization;
using System.Text;

namespace Sosimple
{
    internal static class Proxy
    {
        public const string DefaultAddress = "127.0.0.1:9150";
        public const string EnabledKey = "ProxyEnabled";
        public const string AddressKey = "Proxy";

        /// <summary>Адрес без схемы — SOCKS5; иначе socks5://, http:// или https://. hostPort — «хост:порт».</summary>
        public static bool TryNormalize(string input, out string scheme, out string hostPort)
        {
            scheme = null;
            hostPort = null;
            if (input == null) return false;
            string s = input.Trim();
            int k = s.IndexOf("://", StringComparison.Ordinal);
            if (k >= 0)
            {
                scheme = s.Substring(0, k).ToLowerInvariant();
                if (scheme == "socks5h") scheme = "socks5";
                if (scheme != "socks5" && scheme != "http" && scheme != "https") return false;
                s = s.Substring(k + 3);
            }
            else scheme = "socks5";
            // всё, из чего можно собрать лишнюю команду в PAC-сценарии, — не адрес
            if (s.Length == 0 || s.IndexOfAny(new[] { '/', '\\', ' ', '\t', '@', '?', '#', '"', '\'', ';', '(', ')', '{', '}' }) >= 0) return false;
            string host, port;
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                int e = s.IndexOf(']');
                if (e < 0 || e + 1 >= s.Length || s[e + 1] != ':') return false;
                host = s.Substring(0, e + 1);
                port = s.Substring(e + 2);
            }
            else
            {
                int c = s.LastIndexOf(':');
                if (c <= 0) return false;
                host = s.Substring(0, c);
                port = s.Substring(c + 1);
            }
            int p;
            if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out p) || p < 1 || p > 65535) return false;
            if (!s.StartsWith("[", StringComparison.Ordinal) && host.IndexOf(':') >= 0) return false;
            hostPort = host.ToLowerInvariant() + ":" + p.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>Одинаковы ли два адреса (с учётом подразумеваемой схемы и регистра).</summary>
        public static bool SameAddress(string a, string b)
        {
            string sa, ha, sb, hb;
            return TryNormalize(a, out sa, out ha) && TryNormalize(b, out sb, out hb) && sa == sb && ha == hb;
        }

        public static string PacFor(string scheme, string hostPort)
        {
            string token = scheme == "http" ? "PROXY" : scheme == "https" ? "HTTPS" : "SOCKS5";
            return "function FindProxyForURL(url,host){if(host==\"firestore.googleapis.com\")return \"DIRECT\";" +
                "if(dnsDomainIs(host,\".googleapis.com\")||dnsDomainIs(host,\".gstatic.com\")||dnsDomainIs(host,\".google.com\")||" +
                "dnsDomainIs(host,\".firebaseapp.com\")||dnsDomainIs(host,\".googleusercontent.com\"))return \"" + token + " " + hostPort + "; DIRECT\";" +
                "return \"DIRECT\";}";
        }

        /// <summary>Аргумент браузера: пустая строка — прокси выключен; error — адрес неверен (когда включён).</summary>
        public static string ArgumentFor(bool enabled, string address, out string error)
        {
            error = null;
            if (!enabled) return "";
            string scheme, hostPort;
            if (!TryNormalize(address, out scheme, out hostPort)) { error = "bad address: " + address; return ""; }
            return "--proxy-pac-url=data:application/x-ns-proxy-autoconfig;base64," +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(PacFor(scheme, hostPort)));
        }

        public static string PacForAddress(string address)
        {
            string scheme, hostPort;
            return TryNormalize(address, out scheme, out hostPort) ? PacFor(scheme, hostPort) : null;
        }
    }
}
