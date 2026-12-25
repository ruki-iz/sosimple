// Настройки программы: ключ=значение в ini-файле (размер и положение окна, прокси).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Sosimple
{
    internal sealed class Config
    {
        readonly string path;
        readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Config(string filePath)
        {
            path = filePath;
            try
            {
                if (File.Exists(path))
                {
                    foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        int eq = line.IndexOf('=');
                        if (line.Length == 0 || line[0] == '#' || eq <= 0) continue;
                        values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                }
            }
            catch { }
        }

        public int GetInt(string key, int fallback)
        {
            string s;
            int v;
            if (values.TryGetValue(key, out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }

        public string GetString(string key, string fallback)
        {
            string s;
            if (values.TryGetValue(key, out s) && !string.IsNullOrWhiteSpace(s)) return s.Trim();
            return fallback;
        }

        // обе возвращают false, если записать не удалось (значения в памяти всё равно обновлены)

        public bool SetInt(string key, int value)
        {
            values[key] = value.ToString(CultureInfo.InvariantCulture);
            return Save();
        }

        public bool SetString(string key, string value)
        {
            values[key] = value ?? "";
            return Save();
        }

        bool Save()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, string> kv in values) lines.Add(kv.Key + "=" + kv.Value);
                File.WriteAllLines(path, lines.ToArray(), Encoding.UTF8);
                return true;
            }
            catch { return false; }
        }
    }
}
