// Окно «Настройки» (пункт меню значка): галочка и адрес прокси для страницы.
// Само программу не перезапускает: сохраняет settings.ini и через ProxyChanged сообщает MainForm,
// что прокси изменился (аргументы браузера действуют только при его создании — нужен перезапуск).
using System;
using System.Drawing;
using System.Windows.Forms;

namespace Sosimple
{
    internal sealed class SettingsForm : Form
    {
        readonly Config config;
        readonly string lang;
        readonly float scale;
        CheckBox chkProxy;
        TextBox txtAddress;
        Label lblAddress, lblHint, lblError;
        Button btnOk, btnCancel;

        /// <summary>Включённость или адрес прокси отличаются от прежних — программе нужен перезапуск.</summary>
        public bool ProxyChanged { get; private set; }

        public bool ProxyEnabled { get { return chkProxy.Checked; } }
        public string AddressText { get { return txtAddress.Text; } set { txtAddress.Text = value ?? ""; } }
        // отдельный признак: Control.Visible у не показанного окна всегда false
        bool errorShown;
        public bool ErrorShown { get { return errorShown; } }

        public SettingsForm(Config config, string lang, float scale, Icon appIcon)
        {
            this.config = config;
            this.lang = lang;
            this.scale = scale > 0 ? scale : 1f;
            Text = T("Настройки", "Settings");
            Icon = appIcon;
            // размеры заданы в логических пикселях и умножаются на масштаб экрана здесь:
            // WinForms его определяет неверно (системный DPI, а не DPI монитора)
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(474), S(258));

            chkProxy = new CheckBox();
            chkProxy.SetBounds(S(16), S(16), S(440), S(24));
            chkProxy.Text = T("Использовать прокси для синхронизации", "Use a proxy for sync");
            chkProxy.Checked = config.GetInt(Proxy.EnabledKey, 1) != 0;

            txtAddress = new TextBox();
            txtAddress.SetBounds(S(150), S(48), S(306), 0);
            txtAddress.Text = config.GetString(Proxy.AddressKey, Proxy.DefaultAddress);

            lblAddress = new Label();
            lblAddress.AutoSize = true;
            lblAddress.Text = T("Адрес прокси:", "Proxy address:");
            lblAddress.Location = new Point(S(36), 0);

            lblHint = new Label();
            lblHint.AutoSize = true;
            lblHint.MaximumSize = new Size(S(420), 0);
            lblHint.Location = new Point(S(36), S(84));
            lblHint.ForeColor = Color.DimGray;
            lblHint.Font = new Font(Font.FontFamily, 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            lblHint.Text = T("Например: 127.0.0.1:9150 (SOCKS5) или http://127.0.0.1:8080.\n" +
                             "Через прокси идут серверы входа Google и загрузка Firebase;\n" +
                             "обмен задачами идёт напрямую.\n" +
                             "После сохранения программа перезапустится.",
                             "For example: 127.0.0.1:9150 (SOCKS5) or http://127.0.0.1:8080.\n" +
                             "Google sign-in servers and Firebase downloads go through the proxy;\n" +
                             "tasks are synced directly.\n" +
                             "The app restarts after saving.");

            lblError = new Label();
            lblError.AutoSize = true;
            lblError.MaximumSize = new Size(S(420), 0);
            lblError.Location = new Point(S(36), S(154));
            lblError.ForeColor = Color.FromArgb(0xdc, 0x26, 0x26);
            lblError.Font = new Font(Font.FontFamily, 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            lblError.Visible = false;

            btnCancel = new Button();
            btnCancel.SetBounds(S(366), S(214), S(96), S(30));
            btnCancel.Text = T("Отмена", "Cancel");
            btnCancel.DialogResult = DialogResult.Cancel;

            btnOk = new Button();
            btnOk.SetBounds(S(262), S(214), S(96), S(30));
            btnOk.Text = T("Сохранить", "Save");
            btnOk.Click += OnOk;

            Controls.AddRange(new Control[] { chkProxy, lblAddress, txtAddress, lblHint, lblError, btnOk, btnCancel });
            lblAddress.Top = txtAddress.Top + Math.Max(0, (txtAddress.Height - lblAddress.PreferredHeight) / 2);
            AcceptButton = btnOk;
            CancelButton = btnCancel;
            chkProxy.CheckedChanged += delegate { SyncEnabled(); };
            SyncEnabled();
        }

        int S(int v) { return (int)Math.Round(v * scale); }

        // для самопроверки (окно при этом не показывается)
        internal void ClickOk() { OnOk(btnOk, EventArgs.Empty); }
        internal void SetProxyEnabled(bool on) { chkProxy.Checked = on; }

        string T(string ru, string en) { return lang == "en" ? en : ru; }

        void SyncEnabled()
        {
            txtAddress.Enabled = chkProxy.Checked;
            lblAddress.ForeColor = chkProxy.Checked ? SystemColors.WindowText : SystemColors.GrayText;
        }

        void ShowError(string text)
        {
            lblError.Text = text;
            lblError.Visible = true;
            errorShown = true;
        }

        void OnOk(object sender, EventArgs e)
        {
            bool enabled = chkProxy.Checked;
            string address = txtAddress.Text.Trim();
            string scheme, hostPort;
            bool valid = Proxy.TryNormalize(address, out scheme, out hostPort);
            if (enabled && !valid)
            {
                ShowError(T("Не понял адрес. Нужен вид «127.0.0.1:9150», «socks5://127.0.0.1:9150» или «http://127.0.0.1:8080».",
                    "Can't read this address. Use the form \"127.0.0.1:9150\", \"socks5://127.0.0.1:9150\" or \"http://127.0.0.1:8080\"."));
                txtAddress.Focus();
                txtAddress.SelectAll();
                return;
            }
            bool wasEnabled = config.GetInt(Proxy.EnabledKey, 1) != 0;
            string wasAddress = config.GetString(Proxy.AddressKey, Proxy.DefaultAddress);
            ProxyChanged = enabled != wasEnabled || (enabled && !Proxy.SameAddress(address, wasAddress));
            // адрес хранится в каноническом виде («socks5://…» и «…» — один адрес) и сохраняется
            // даже при выключенной галочке — чтобы вернуться при включении
            bool saved = config.SetInt(Proxy.EnabledKey, enabled ? 1 : 0);
            if (valid) saved &= config.SetString(Proxy.AddressKey, (scheme == "socks5" ? "" : scheme + "://") + hostPort);
            if (!saved)
            {
                ShowError(T("Не удалось сохранить настройку: папка данных недоступна для записи.",
                    "Could not save the setting: the data folder is not writable."));
                return;
            }
            DialogResult = DialogResult.OK;
        }
    }
}
