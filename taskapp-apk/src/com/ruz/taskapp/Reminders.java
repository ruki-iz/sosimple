package com.ruz.taskapp;

import android.app.AlarmManager;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Build;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.HashSet;
import java.util.Set;

/**
 * Хранилище расписания напоминаний + планировка будильников.
 * Будильники не переживают перезагрузку и обновление пакета — расписание
 * хранится в файле и восстанавливается BootReceiver'ом, а также само
 * перепланируется при каждом открытии приложения (страница присылает
 * расписание после каждой правки).
 */
public final class Reminders {
    static final String CHANNEL_ID = "reminders";
    private static final String STORE_FILE = "reminders.json";
    private static final String PREFS = "reminders";
    private static final String KEY_CODES = "codes";

    private Reminders() {}

    /** новое расписание от страницы: сохранить файл и перестроить будильники.
     *  Битый json не должен стирать прошлые будильники — молча выходим */
    static void update(Context ctx, String json) {
        if (json == null) return;
        JSONArray arr;
        try {
            arr = new JSONArray(json);
        } catch (Exception e) {
            return;
        }
        // гасим уведомления слотов, ушедших из расписания (1.15.0) — ДО
        // перезаписи файла: дифф сравнивает со СТАРЫМ расписанием
        cancelObsoleteNotifications(ctx, arr);
        try {
            File f = new File(ctx.getFilesDir(), STORE_FILE);
            FileOutputStream fos = new FileOutputStream(f);
            fos.write(json.getBytes(StandardCharsets.UTF_8));
            fos.close();
        } catch (Exception ignored) {}
        rescheduleAll(ctx);
    }

    /** уведомление публикуется только для элемента расписания, поэтому
     *  «был в старом расписании, нет в новом» = «уведомление устарело»:
     *  задачу подтвердили/перенесли/выполнили/удалили или выключили
     *  напоминания категории. Наступившие, но нерешённые слоты страница
     *  держит в расписании с прошлым at — они в keep и не гасятся.
     *  cancel по несуществующему id — безвредный no-op, будильники это
     *  не трогает (гасятся только уведомления) */
    private static void cancelObsoleteNotifications(Context ctx, JSONArray fresh) {
        try {
            Set<String> keep = new HashSet<>();
            for (int i = 0; i < fresh.length(); i++) {
                String id = fresh.getJSONObject(i).optString("id", "");
                if (id.length() > 0) keep.add(id);
            }
            JSONArray old = new JSONArray(readStore(ctx));
            NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
            if (nm == null) return;
            for (int i = 0; i < old.length(); i++) {
                String id = old.getJSONObject(i).optString("id", "");
                if (id.length() == 0 || keep.contains(id)) continue;
                int code = id.hashCode() & 0x7fffffff;
                if (code == 0) code = 1;
                nm.cancel(code);
            }
        } catch (Exception ignored) {}
    }

    /** отменить старые будильники и расставить по текущему расписанию.
     *  v1.9.5: возврат к лестнице setExactAndAllowWhileIdle/setWindow (схема
     *  до 1.9.2 — на ней пуши работали стабильно) вместо setAlarmClock:
     *  эксперимент 1.9.2/1.9.3 УБИЛ ВСЕ пуши на Samsung A57. Плюс изоляция
     *  по записи: раньше один try обнимал весь цикл — исключение на первом
     *  будильнике после отмены старых оставляло НОЛЬ будильников */
    static void rescheduleAll(Context ctx) {
        rescheduleAll(ctx, false);
    }

    /** afterBoot (1.17.0) — вызов после ПЕРЕЗАГРУЗКИ: будильники и уведомления
     *  её не переживают, поэтому для записей с прошедшим at
     *  — упреждение «за N минут» истекло, пока устройство было выключено, а
     *    сам срок ещё впереди — будильник ставится на сам срок (иначе
     *    напоминание терялось молча);
     *  — наступивший нерешённый слот (due, страница держит его в расписании
     *    с заголовком и текстом) — уведомление выставляется заново.
     *  При обычном обновлении расписания и обновлении пакета уведомления не
     *  терялись — там прошедшие at просто пропускаются, как раньше */
    static void rescheduleAll(Context ctx, boolean afterBoot) {
        AlarmManager am = (AlarmManager) ctx.getSystemService(Context.ALARM_SERVICE);
        if (am == null) return;
        Set<String> old = prefs(ctx).getStringSet(KEY_CODES, null);
        if (old != null) {
            for (String s : old) {
                int code;
                try { code = Integer.parseInt(s); } catch (NumberFormatException nfe) { continue; }
                am.cancel(operation(ctx, code, null, null, null, null, null));
            }
        }
        Set<String> codes = new HashSet<>();
        boolean exact = exactAllowed(am);
        long now = System.currentTimeMillis();
        try {
            JSONArray arr = new JSONArray(readStore(ctx));
            for (int i = 0; i < arr.length(); i++) {
                JSONObject o = arr.getJSONObject(i);
                long at = o.optLong("at", 0);
                String id = o.optString("id", "");
                String title = o.optString("title", "");
                String text = o.optString("text", "");
                String taskId = o.optString("taskId", "");
                String slotTs = o.optString("slot", "");
                String confirmLabel = o.optString("confirmLabel", "");
                if (at <= now || id.length() == 0) {
                    if (afterBoot && id.length() > 0) {
                        int code = id.hashCode() & 0x7fffffff;
                        if (code == 0) code = 1;
                        try {
                            long slot = parseIso(slotTs);
                            if (slot > now) {
                                scheduleOne(ctx, am, exact, slot, code, title, text, taskId, slotTs, confirmLabel);
                                codes.add(String.valueOf(code));
                            } else if (o.optBoolean("due", false)) {
                                notifyReminder(ctx, code, title, text, taskId, slotTs, confirmLabel);
                            }
                        } catch (Exception ignored) {}
                    }
                    continue;
                }
                // строго положительный код (requestCode будильника = id уведомления)
                int code = id.hashCode() & 0x7fffffff;
                if (code == 0) code = 1;
                // ошибка одной записи не трогает остальные
                try {
                    scheduleOne(ctx, am, exact, at, code, title, text, taskId, slotTs, confirmLabel);
                    codes.add(String.valueOf(code));
                } catch (Exception ignored) {}
            }
        } catch (Exception ignored) {}
        prefs(ctx).edit().putStringSet(KEY_CODES, codes).apply();
    }

    /** одна запись расписания: точный будильник там, где разрешено
     *  (USE_EXACT_ALARM на Android 13+ выдаётся автоматически, SCHEDULE_EXACT_ALARM
     *  покрывает Android 12), без разрешения — «будильник» setAlarmClock (не
     *  требует разрешения и срабатывает точно) вместо окна ±10 минут */
    private static void scheduleOne(Context ctx, AlarmManager am, boolean exact, long at, int code,
                                    String title, String text, String taskId, String slotTs, String confirmLabel) {
        if (exact) {
            am.setExactAndAllowWhileIdle(AlarmManager.RTC_WAKEUP, at,
                    operation(ctx, code, title, text, taskId, slotTs, confirmLabel));
        } else {
            am.setAlarmClock(new AlarmManager.AlarmClockInfo(at, launchPi(ctx)),
                    operation(ctx, code, title, text, taskId, slotTs, confirmLabel));
        }
    }

    private static boolean exactAllowed(AlarmManager am) {
        if (Build.VERSION.SDK_INT >= 31) {
            try { return am.canScheduleExactAlarms(); } catch (Exception e) { return false; }
        }
        return true;
    }

    /** ISO-время слота из расписания (страница пишет toISOString: UTC с
     *  миллисекундами и Z) в эпоху-миллисекунды; неразборчивое — 0 */
    private static long parseIso(String iso) {
        if (iso == null || iso.isEmpty()) return 0;
        try {
            java.text.SimpleDateFormat f = new java.text.SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'", java.util.Locale.US);
            f.setTimeZone(java.util.TimeZone.getTimeZone("UTC"));
            return f.parse(iso).getTime();
        } catch (Exception e) {
            try {
                java.text.SimpleDateFormat f = new java.text.SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", java.util.Locale.US);
                f.setTimeZone(java.util.TimeZone.getTimeZone("UTC"));
                return f.parse(iso).getTime();
            } catch (Exception ignored) {
                return 0;
            }
        }
    }

    /** системная иконка будильника показывает приложение по тапу */
    private static PendingIntent launchPi(Context ctx) {
        Intent i = ctx.getPackageManager().getLaunchIntentForPackage(ctx.getPackageName());
        if (i == null) return null;
        i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        int flags = PendingIntent.FLAG_UPDATE_CURRENT;
        if (Build.VERSION.SDK_INT >= 23) flags |= PendingIntent.FLAG_IMMUTABLE;
        return PendingIntent.getActivity(ctx, 0, i, flags);
    }

    private static PendingIntent operation(Context ctx, int code, String title, String text, String taskId, String slotTs, String confirmLabel) {
        Intent i = new Intent(ctx, ReminderReceiver.class);
        if (title != null) {
            i.putExtra("title", title);
            i.putExtra("text", text);
            i.putExtra("taskId", taskId);
            i.putExtra("slotTs", slotTs);
            i.putExtra("confirmLabel", confirmLabel);
            i.putExtra("notifId", code);
        }
        int flags = PendingIntent.FLAG_UPDATE_CURRENT;
        if (Build.VERSION.SDK_INT >= 23) flags |= PendingIntent.FLAG_IMMUTABLE;
        return PendingIntent.getBroadcast(ctx, code, i, flags);
    }

    static void notifyReminder(Context ctx, int notifId, String title, String text, String taskId, String slotTs, String confirmLabel) {
        NotificationManager nm = (NotificationManager) ctx.getSystemService(Context.NOTIFICATION_SERVICE);
        if (nm == null) return;
        ensureChannel(nm);
        Notification.Builder b = Build.VERSION.SDK_INT >= 26
                ? new Notification.Builder(ctx, CHANNEL_ID)
                : new Notification.Builder(ctx);
        b.setSmallIcon(android.R.drawable.ic_popup_reminder)
                .setContentTitle(title == null ? "" : title)
                .setStyle(new Notification.BigTextStyle().bigText(text == null ? "" : text))
                .setAutoCancel(true);
        Intent open = ctx.getPackageManager().getLaunchIntentForPackage(ctx.getPackageName());
        if (open != null) {
            open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            // тап по телу уведомления открывает приложение НА задаче: страница
            // прокрутит к карточке и подсветит (см. MainActivity.handleFocusIntent).
            // Попытка 1.11.6 сделать тап у повторов подтверждением слота
            // отменена — пользователь счёл поведение неочевидным
            open.putExtra("focusTaskId", taskId == null ? "" : taskId);
            int flags = PendingIntent.FLAG_UPDATE_CURRENT;
            if (Build.VERSION.SDK_INT >= 23) flags |= PendingIntent.FLAG_IMMUTABLE;
            // requestCode = notifId: у каждого уведомления СВОЙ PendingIntent,
            // иначе общий requestCode 0 перетирал бы extras последним пушем
            // и старый тап открывал бы задачу нового
            b.setContentIntent(PendingIntent.getActivity(ctx, notifId, open, flags));
        }
        // кнопка «Подтвердить» (только у повторяющихся задач): тап открывает
        // приложение НА задаче, страница переносит слот на следующий срок
        // (runNativeConfirm — мгновенно, 1.13.0), MainActivity гасит
        // уведомление по notifId. 1.13.0: ПРЯМОЙ PendingIntent.getActivity
        // на MainActivity вместо broadcast-трамплина ConfirmReceiver —
        // с Android 12 запуск активности из receiver'а, вызванного тапом по
        // уведомлению, запрещён системой (notification trampoline ban):
        // приложение молча не открывалось, подтверждение и обновление виджета
        // зависали до следующего открытия приложения. Слот нужен странице
        // для гварда устаревания (уведомление могло прожить до переноса).
        // Кнопку в свёрнутой строке шторки Android не показывает (только
        // раскрытый вид и heads-up в момент прихода) — это ограничение системы
        if (confirmLabel != null && confirmLabel.length() > 0) {
            Intent ci = new Intent(ctx, MainActivity.class);
            ci.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            ci.putExtra("confirmTaskId", taskId);
            ci.putExtra("confirmSlotTs", slotTs);
            ci.putExtra("notifId", notifId);
            // заодно фокус на задаче: перенос виден сразу (perform() при
            // silent не прокручивает к карточке сам)
            ci.putExtra("focusTaskId", taskId == null ? "" : taskId);
            int flags = PendingIntent.FLAG_UPDATE_CURRENT;
            if (Build.VERSION.SDK_INT >= 23) flags |= PendingIntent.FLAG_IMMUTABLE;
            PendingIntent pi = PendingIntent.getActivity(ctx, notifId, ci, flags);
            b.addAction(new Notification.Action.Builder(null, confirmLabel, pi).build());
        }
        try {
            nm.notify(notifId, b.build());
        } catch (SecurityException ignored) {}
    }

    private static void ensureChannel(NotificationManager nm) {
        if (Build.VERSION.SDK_INT < 26) return;
        NotificationChannel ch = new NotificationChannel(CHANNEL_ID,
                "Напоминания о дедлайнах", NotificationManager.IMPORTANCE_HIGH);
        nm.createNotificationChannel(ch);
    }

    private static SharedPreferences prefs(Context ctx) {
        return ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    private static String readStore(Context ctx) {
        try {
            File f = new File(ctx.getFilesDir(), STORE_FILE);
            if (!f.exists()) return "[]";
            FileInputStream fis = new FileInputStream(f);
            byte[] buf = new byte[(int) f.length()];
            int read = fis.read(buf);
            fis.close();
            return new String(buf, 0, Math.max(0, read), StandardCharsets.UTF_8);
        } catch (Exception e) {
            return "[]";
        }
    }
}
