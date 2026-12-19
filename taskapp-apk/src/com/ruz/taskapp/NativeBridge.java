package com.ruz.taskapp;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.Uri;
import android.os.Build;
import android.os.PowerManager;
import android.provider.Settings;
import android.webkit.JavascriptInterface;

/**
 * Мост JS -> нативная сторона. Страница отдаёт ПОЛНОЕ расписание будущих
 * напоминаний после каждой правки; обёртка хранит его в файле и перестраивает
 * будильники. Методы вызываются на фоновом потоке WebView.
 */
public class NativeBridge {
    private final Context ctx;
    // исходная активити (методам вроде startVoiceInput нужен
    // startActivityForResult, доступный только у Activity, не у контекста);
    // у остальных методов активити не требуется — они живут на ctx
    private final Activity activity;

    public NativeBridge(Context ctx) {
        this.ctx = ctx.getApplicationContext();
        this.activity = (ctx instanceof Activity) ? (Activity) ctx : null;
    }

    @JavascriptInterface
    public void updateReminders(String json) {
        Reminders.update(ctx, json);
    }

    /** виджет на рабочем столе: снимок закреплённых и задач на сегодня
     *  (JSON от страницы). Страница присылает его после каждого изменения
     *  списка — виджет перерисовывается немедленно; данные дублируются в
     *  filesDir/widget_data.json для системных обновлений (30 мин/ребут) */
    @JavascriptInterface
    public void updateWidget(String json) {
        TaskWidgetProvider.pushUpdate(ctx, json);
    }

    /** страница сообщает фактическую тему ('dark'/'light') — обёртка красит
     *  окно/статусбар ДО первой отрисовки, чтобы холодный старт не светил белым */
    @JavascriptInterface
    public void setTheme(String theme) {
        SharedPreferences sp = ctx.getSharedPreferences("ui", Context.MODE_PRIVATE);
        sp.edit().putString("theme", "dark".equals(theme) ? "dark" : "light").apply();
        // (1.17.0) фон окна и системные панели — сразу: активити не пересоздаётся
        // (configChanges), смена темы «системная» сама их не перекрасит.
        // Мост работает на потоке WebView — хоп на UI-поток
        final Activity a = activity;
        if (a != null) {
            a.runOnUiThread(new Runnable() {
                @Override
                public void run() {
                    if (a.isFinishing()) return;
                    ((MainActivity) a).applyWindowTheme();
                }
            });
        }
    }

    /** системные настройки уведомлений этого приложения (кнопка в настройках
     *  страницы: «разрешить ли пуши» — Android 13+ просит разрешение один раз,
     *  если его отклонили, вернуть можно только отсюда) */
    @JavascriptInterface
    public void openNotificationSettings() {
        Intent i;
        if (Build.VERSION.SDK_INT >= 26) {
            i = new Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS);
            i.putExtra(Settings.EXTRA_APP_PACKAGE, ctx.getPackageName());
        } else {
            i = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                    Uri.parse("package:" + ctx.getPackageName()));
        }
        i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        try { ctx.startActivity(i); } catch (Exception ignored) {}
    }

    /** статус разрешения уведомлений (1.16.0): страница красит кнопку
     *  «Уведомления» — зелёная подпись с галкой, когда разрешены.
     *  До Android 13 разрешения на уведомления не существовало,
     *  там всегда «разрешено» */
    @JavascriptInterface
    public boolean notificationsGranted() {
        try {
            if (Build.VERSION.SDK_INT < 33) return true;
            return ctx.checkSelfPermission("android.permission.POST_NOTIFICATIONS")
                    == android.content.pm.PackageManager.PERMISSION_GRANTED;
        } catch (Exception e) {
            return false;
        }
    }

    /** статус батарейного исключения: страница показывает его под кнопкой —
     *  прямой запрос при уже данном исключении — пустой no-op (диалог не
     *  показывается) и кнопка выглядела мёртвой */
    @JavascriptInterface
    public boolean isIgnoringBatteryOptimizations() {
        try {
            PowerManager pm = (PowerManager) ctx.getSystemService(Context.POWER_SERVICE);
            return pm != null && pm.isIgnoringBatteryOptimizations(ctx.getPackageName());
        } catch (Exception e) {
            return false;
        }
    }

    /** голосовой ввод задачи (1.14.0): системный диалог распознавания речи
     *  (RecognizerIntent.ACTION_RECOGNIZE_SPEECH) — разрешений не требует,
     *  микрофон внутри системного окна; резолву интента на Android 11+
     *  служит <queries> в манифесте. startActivityForResult доступен только
     *  у Activity, а методы моста выполняются на фоновом потоке WebView —
     *  хоп на UI-поток активити; lang — язык распознавания с страницы
     *  (localeStr), prompt — надпись в системном окне */
    @JavascriptInterface
    public void startVoiceInput(final String lang, final String prompt) {
        if (activity == null) return;
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                ((MainActivity) activity).startVoiceInput(lang, prompt);
            }
        });
    }

    /** системный вопрос «работать без оптимизации батареи»: без этого
     *  исключения Самсунг в глубоком сне глушит даже точные будильники.
     *  Если исключение УЖЕ дано — прямой запрос на части прошивок не
     *  показывает ничего: открываем общий список, где статус приложения
     *  виден (кнопка больше не «мёртвая») */
    @JavascriptInterface
    public void openBatterySettings() {
        boolean already = false;
        try {
            PowerManager pm = (PowerManager) ctx.getSystemService(Context.POWER_SERVICE);
            already = pm != null && pm.isIgnoringBatteryOptimizations(ctx.getPackageName());
        } catch (Exception ignored) {}
        if (!already) {
            try {
                Intent i = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                        Uri.parse("package:" + ctx.getPackageName()));
                i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                ctx.startActivity(i);
                return;
            } catch (Exception ignored) {}
        }
        try {
            Intent i = new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS);
            i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            ctx.startActivity(i);
        } catch (Exception ignored) {}
    }
}
