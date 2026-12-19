package com.ruz.taskapp;

import android.app.Activity;
import android.app.NotificationManager;
import android.content.ActivityNotFoundException;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.drawable.ColorDrawable;
import android.os.Build;
import android.os.Bundle;
import android.speech.RecognizerIntent;
import android.view.View;
import android.webkit.WebChromeClient;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Toast;
import java.util.ArrayList;

public class MainActivity extends Activity {
    private WebView webView;
    private boolean pageReady = false;
    private String pendingConfirmTaskId = null;
    private String pendingConfirmSlotTs = null;
    private String pendingFocusTaskId = null;
    // голосовой ввод (1.14.0): транскрипт системного диалога распознавания;
    // pending+флаг, как у confirm/focus: null-транскрипт — валидный
    // результат («не распознано»), поэтому пустоту отличает флаг
    private static final int REQ_VOICE = 2;
    private boolean hasPendingVoice = false;
    private String pendingVoiceTranscript = null;
    private long lastBackExitAsk = 0;

    /** тема для холодного старта: страница сообщает её через мост
     *  (applyTheme -> AppNative.setTheme); до первого отчёта — системная,
     *  дефолт темы приложения «системная» */
    private static boolean darkStartup(Context ctx) {
        String t = ctx.getSharedPreferences("ui", Context.MODE_PRIVATE).getString("theme", null);
        if ("dark".equals(t)) return true;
        if ("light".equals(t)) return false;
        int mask = ctx.getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK;
        return mask == Configuration.UI_MODE_NIGHT_YES;
    }

    private static int pageBackground(boolean dark) {
        return dark ? 0xFF1A1A1A : 0xFFF0F2F5;
    }

    /** фон окна и системных панелей — по теме страницы (вынесено из onCreate,
     *  1.17.0): с configChanges активити НЕ пересоздаётся при повороте и смене
     *  темы системы, и панелям нужен тот же refresh вручную — из
     *  onConfigurationChanged и из моста, когда страница сменила тему */
    void applyWindowTheme() {
        if (isFinishing()) return;
        int pageBg = pageBackground(darkStartup(this));
        getWindow().setBackgroundDrawable(new ColorDrawable(pageBg));
        if (webView != null) webView.setBackgroundColor(pageBg);
        if (Build.VERSION.SDK_INT >= 21) {
            getWindow().setStatusBarColor(pageBg);
            getWindow().setNavigationBarColor(pageBg);
            if (Build.VERSION.SDK_INT >= 23) {
                View decor = getWindow().getDecorView();
                int vis = decor.getSystemUiVisibility();
                if (pageBg == 0xFF1A1A1A) vis &= ~View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                else vis |= View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                decor.setSystemUiVisibility(vis);
            }
        }
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        // фон окна/статусбара заранее в цвет страницы (--bg-page темы): тёмная
        // тема не должна «выжигать глаза» белым, пока страница грузится
        boolean dark = darkStartup(this);
        int pageBg = pageBackground(dark);
        getWindow().setBackgroundDrawable(new ColorDrawable(pageBg));
        webView = new WebView(this);
        webView.setBackgroundColor(pageBg);
        setContentView(webView);
        if (Build.VERSION.SDK_INT >= 21) {
            getWindow().setStatusBarColor(pageBg);
            getWindow().setNavigationBarColor(pageBg);
            if (Build.VERSION.SDK_INT >= 23) {
                View decor = getWindow().getDecorView();
                int vis = decor.getSystemUiVisibility();
                if (dark) vis &= ~View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                else vis |= View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR;
                decor.setSystemUiVisibility(vis);
            }
        }

        WebSettings s = webView.getSettings();
        s.setJavaScriptEnabled(true);
        // приложение хранит всё в localStorage
        s.setDomStorageEnabled(true);
        s.setAllowFileAccess(true);
        // у приложения свой размер шрифта в настройках — системный масштаб текста
        // не должен второй раз умножаться на текст WebView
        s.setTextZoom(100);

        webView.setWebViewClient(new WebViewClient() {
            @Override
            public void onPageFinished(WebView view, String url) {
                pageReady = true;
                deliverPendingConfirm();
                deliverPendingFocus();
                deliverPendingVoice();
            }
        });
        // confirm/alert и прочее работает через дефолтный WebChromeClient
        webView.setWebChromeClient(new WebChromeClient());
        // мост напоминаний: страница отдаёт расписание, обёртка планирует будильники
        webView.addJavascriptInterface(new NativeBridge(this), "AppNative");
        webView.loadUrl("file:///android_asset/in_fixed.html");
        // (1.17.0) интент обрабатывается один раз — при СВЕЖЕМ запуске. После
        // смерти процесса в фоне активити пересоздаётся с ТЕМ ЖЕ интентом
        // (savedInstanceState != null): «Подтвердить» из пуша выполнялось бы
        // второй раз — слот повтора уезжал ещё на период
        if (savedInstanceState == null) {
            handleConfirmIntent(getIntent());
            handleFocusIntent(getIntent());
        }

        // Android 13+: показ уведомлений требует явного разрешения
        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission("android.permission.POST_NOTIFICATIONS")
                        != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{"android.permission.POST_NOTIFICATIONS"}, 1);
        }
    }

    @Override
    public void onBackPressed() {
        // системный «Назад» сначала даёт странице закрыть свой верхний слой
        // (окно дедлайна/настроек/выполненных/корзины, попапы, диалоги) —
        // ответ 'true' значит «слой закрыт», выходить не надо
        if (webView != null && pageReady) {
            webView.evaluateJavascript(
                    "window.__nativeBack ? window.__nativeBack() : false",
                    new android.webkit.ValueCallback<String>() {
                        @Override
                        public void onReceiveValue(String value) {
                            if (value != null && value.contains("true")) return;
                            // главный экран: первый «Назад» — предупреждение,
                            // второй подряд (в течение 2с) — выход
                            long now = System.currentTimeMillis();
                            if (now - lastBackExitAsk < 2000) {
                                MainActivity.super.onBackPressed();
                            } else {
                                lastBackExitAsk = now;
                                Toast.makeText(MainActivity.this,
                                        "Нажмите ещё раз для выхода", Toast.LENGTH_SHORT).show();
                            }
                        }
                    });
            return;
        }
        // страница ещё не загрузилась (или её нет) — прежнее поведение
        super.onBackPressed();
    }

    /** задание из пуш-кнопки «Подтвердить» (1.13.0: активность открывается
     *  ПРЯМЫМ PendingIntent.getActivity — трамплин через ConfirmReceiver
     *  запрещён с Android 12): погасить уведомление (кнопка действия, в
     *  отличие от тапа по телу, не автоотменяет его) и вызвать JS переноса
     *  слота — страница выполнит его мгновенно (handleReminderOk instant) */
    private void handleConfirmIntent(Intent i) {
        if (i == null) return;
        String taskId = i.getStringExtra("confirmTaskId");
        if (taskId != null && taskId.length() > 0) {
            int notifId = i.getIntExtra("notifId", -1);
            if (notifId >= 0) {
                NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
                if (nm != null) {
                    try { nm.cancel(notifId); } catch (Exception ignored) {}
                }
            }
            pendingConfirmTaskId = taskId;
            pendingConfirmSlotTs = i.getStringExtra("confirmSlotTs");
            deliverPendingConfirm();
            // (1.17.0) интент обработан: extras снимаются, чтобы пересоздание
            // активити не повторило подтверждение
            i.removeExtra("confirmTaskId");
            i.removeExtra("confirmSlotTs");
            i.removeExtra("notifId");
            if (getIntent() == i) setIntent(i);
        }
    }

    private void deliverPendingConfirm() {
        if (pendingConfirmTaskId == null || webView == null || !pageReady) return;
        // второй аргумент — слот уведомления: страница сверяет его с текущим
        // дедлайном задачи и переносит слот только если он не устарел
        String slot = pendingConfirmSlotTs == null ? "" : pendingConfirmSlotTs;
        String js = "window.__nativeConfirmTask && window.__nativeConfirmTask(" +
                org.json.JSONObject.quote(pendingConfirmTaskId) + "," +
                org.json.JSONObject.quote(slot) + ")";
        webView.evaluateJavascript(js, null);
        pendingConfirmTaskId = null;
        pendingConfirmSlotTs = null;
    }

    /** тап по телу пуша: открыть приложение на задаче — прокрутить к ней
     *  и подсветить (страница сама снимет фильтры, если задачу прячут) */
    private void handleFocusIntent(Intent i) {
        if (i == null) return;
        String taskId = i.getStringExtra("focusTaskId");
        if (taskId != null && taskId.length() > 0) {
            pendingFocusTaskId = taskId;
            deliverPendingFocus();
            // (1.17.0) как у confirm: обработанный extras снять
            i.removeExtra("focusTaskId");
            if (getIntent() == i) setIntent(i);
        }
    }

    private void deliverPendingFocus() {
        if (pendingFocusTaskId == null || webView == null || !pageReady) return;
        String js = "window.__nativeFocusTask && window.__nativeFocusTask(" +
                org.json.JSONObject.quote(pendingFocusTaskId) + ")";
        webView.evaluateJavascript(js, null);
        pendingFocusTaskId = null;
    }

    /** голосовой ввод задачи (1.14.0): мост вызывает на UI-потоке; открываем
     *  системный диалог распознавания (RecognizerIntent) — RECORD_AUDIO не
     *  нужен, микрофон внутри системного окна. НЕТ распознавателя
     *  (ActivityNotFoundException) — доставляем null, страница покажет
     *  «голосовой ввод недоступен» */
    void startVoiceInput(String lang, String prompt) {
        Intent i = new Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH);
        i.putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL,
                RecognizerIntent.LANGUAGE_MODEL_FREE_FORM);
        if (lang != null && lang.length() > 0) {
            i.putExtra(RecognizerIntent.EXTRA_LANGUAGE, lang);
        }
        if (prompt != null && prompt.length() > 0) {
            i.putExtra(RecognizerIntent.EXTRA_PROMPT, prompt);
        }
        try {
            startActivityForResult(i, REQ_VOICE);
        } catch (ActivityNotFoundException e) {
            hasPendingVoice = true;
            pendingVoiceTranscript = null;
            deliverPendingVoice();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != REQ_VOICE) return;
        // пользователь закрыл диалог сам — молча, страницу не дёргаем
        if (resultCode != RESULT_OK) return;
        String text = null;
        if (data != null) {
            ArrayList<String> res = data.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS);
            if (res != null && !res.isEmpty() && res.get(0) != null && res.get(0).trim().length() > 0) {
                text = res.get(0).trim();
            }
        }
        // пустой результат тоже доставляем: страница покажет «не распознано»
        hasPendingVoice = true;
        pendingVoiceTranscript = text;
        deliverPendingVoice();
    }

    /** транскрипт -> страница тем же путём, что pendingConfirm/Focus;
     *  JSONObject.quote(null) даёт "null" — страница отличит по аргументу */
    private void deliverPendingVoice() {
        if (!hasPendingVoice || webView == null || !pageReady) return;
        String js = "window.__nativeVoiceResult && window.__nativeVoiceResult(" +
                org.json.JSONObject.quote(pendingVoiceTranscript) + ")";
        webView.evaluateJavascript(js, null);
        hasPendingVoice = false;
        pendingVoiceTranscript = null;
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        handleConfirmIntent(intent);
        handleFocusIntent(intent);
        deliverPendingConfirm();
        deliverPendingFocus();
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        // активити не пересоздаётся (configChanges в манифесте, 1.17.0): фон
        // окна и системные панели обновляем вручную. Тему «системная» страница
        // перечитает сама и пришлёт повторно (applyTheme -> AppNative.setTheme)
        applyWindowTheme();
    }

    @Override
    protected void onPause() {
        super.onPause();
        if (webView != null) webView.onPause();
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (webView != null) webView.onResume();
    }
}
