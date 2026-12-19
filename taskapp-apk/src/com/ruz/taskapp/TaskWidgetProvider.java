package com.ruz.taskapp;

import android.app.PendingIntent;
import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProvider;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.res.Configuration;
import android.graphics.Color;
import android.net.Uri;
import android.os.Bundle;
import android.view.View;
import android.widget.RemoteViews;

import org.json.JSONArray;
import org.json.JSONObject;

import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Calendar;
import java.util.Date;
import java.util.Locale;

/**
 * Виджет на рабочем столе (1.12.0, переработан в 1.13.0): единый пул строк —
 * закреплённые, просрочка + задачи на сегодня и (по настройке страницы)
 * ближайшие дни. Данные отдаёт страница через мост (NativeBridge.updateWidget)
 * после каждого изменения списка; снимок дублируется в SharedPreferences
 * для системных обновлений (updatePeriodMillis 30 мин) и после перезагрузки.
 * Страница кладёт ГОТОВЫЙ список rows в порядке показа
 * ({id, text, time, date, color, pinned, od, rep} + fs — размер шрифта);
 * провайдер:
 *  — считает, сколько строк влезает по высоте виджета (rowsFor —
 *    OPTION_APPWIDGET_MIN_HEIGHT, шаг строки зависит от fs) и показывает
 *    именно столько; ресайз виджета вызывает onAppWidgetOptionsChanged →
 *    перерисовка (заодно лаунчер заново надувает дерево — чередование
 *    layout'ов гасит «зомби-строки» One UI);
 *  — 1.13.0: просроченные строки БОЛЬШЕ НЕ РОНЯЮТСЯ — показываются с
 *    красной меткой (после полуночи вчерашние строки сами краснеют);
 *  — мета строки: время (сегодня; просрочка «od» — красным) или метка дня
 *    («Завтра», «Сб, 24.11»; у прошедших дат — красным);
 *  — точка строки: круг у дедлайна, квадрат у повтора (rep, как в
 *    календаре приложения), цвет метки — setColorFilter'ом; у закреплённых
 *    вместо точки — наклонённый пин цвета приложения;
 *  — размер текста строки подгоняется под fs из снимка (настройка страницы
 *    «Размер шрифта»);
 *  — «+N» невлезших пишет в правую часть последней показанной строки.
 * Заголовков секций нет. Веб-код в виджеты не встраивается — рендерим
 * RemoteViews из готовых строк.
 */
public class TaskWidgetProvider extends AppWidgetProvider {

    private static final String PREFS = "widget";
    private static final String KEY_DATA = "data";
    private static final int MAX_ROWS = 12;
    /** чередование layout'ов (1.11.20): RemoteViews применяются лаунчером к
     *  УЖЕ надутому дереву, и часть команд (setViewVisibility GONE) может
     *  не примениться — на One UI закреплённая строка оставалась видимой
     *  при З:0. Разный layout id заставляет лаунчер пересобрать дерево
     *  с нуля перед применением команд */
    private static boolean altLayout = false;

    /** сохранить снимок страницы и перерисовать все экземпляры виджета.
     *  Вызывается из NativeBridge.updateWidget (поток WebView —
     *  SharedPreferences/RemoteViews потокобезопасны) */
    public static void pushUpdate(Context ctx, String json) {
        if (json != null && !json.isEmpty()) {
            SharedPreferences.Editor e = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit();
            e.putString(KEY_DATA, json);
            e.apply();
        }
        refresh(ctx);
    }

    /** перерисовать виджет из сохранённого снимка (системные обновления).
     *  У каждого экземпляра СВОЯ высота и СВОЙ набор показанных строк —
     *  RemoteViews собирается и ставится персонально (1.12.0). Корень
     *  снимка парсится один раз: fontSize из него нужен rowsFor каждого
     *  экземпляра */
    public static void refresh(Context ctx) {
        try {
            AppWidgetManager mgr = AppWidgetManager.getInstance(ctx);
            int[] ids = mgr.getAppWidgetIds(new ComponentName(ctx, TaskWidgetProvider.class));
            if (ids.length == 0) return;
            String data = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(KEY_DATA, "{}");
            JSONObject root = null;
            if (data != null && !data.isEmpty() && !"{}".equals(data.trim())) {
                try { root = new JSONObject(data); } catch (Exception ignored) { root = null; }
            }
            int fontSize = 13;
            if (root != null) {
                fontSize = root.optInt("fs", 13);
                if (fontSize < 9 || fontSize > 20) fontSize = 13; // мусор в снимке — дефолт
            }
            for (int id : ids) {
                mgr.updateAppWidget(id, buildRemoteViews(ctx, root, rowsFor(ctx, mgr, id, fontSize), id, fontSize));
            }
        } catch (Exception e) {
            android.util.Log.w("TaskWidget", "refresh failed", e);
        }
    }

    @Override
    public void onUpdate(Context context, AppWidgetManager appWidgetManager, int[] appWidgetIds) {
        refresh(context);
    }

    /** ресайз виджета на рабочем столе: пересчитать строки под новую
     *  высоту. Раньше (до 1.12.0) ресайз просто тянул последний кадр —
     *  на One UI именно это возвращало «зомби-строки» (пустой зазор под
     *  «Прикреплёнными» на скриншоте пользователя) */
    @Override
    public void onAppWidgetOptionsChanged(Context context, AppWidgetManager appWidgetManager,
                                          int appWidgetId, Bundle newOptions) {
        refresh(context);
    }

    /** сколько строк влезает: высота виджета в dp от лаунчера минус паддинг
     *  корня (10+10dp) и запас, делённая на высоту строки. Шаг строки (1.13.0)
     *  зависит от размера шрифта из снимка: текст fontSize sp даёт строку
     *  высотой ~fontSize*1.15 + 2+2dp паддинг ряда (в 1.12.x ряд был 3+3dp,
     *  а шаг считался 26dp — виджет недобирал ~2 строки). fontScale масштабирует
     *  текст. Пол шага — 18dp (1.17.0): у «Мелкого» шрифта 11sp формула даёт
     *  16.6dp — теснее реального ряда, и последняя строка резалась снизу.
     *  Направление ошибки — недобор: лишняя пустая полоса снизу лучше
     *  обрезанной строки. Опций ещё нет (старые лаунчеры) — прежние 6 строк */
    private static int rowsFor(Context ctx, AppWidgetManager mgr, int appWidgetId, int fontSize) {
        Bundle o = mgr.getAppWidgetOptions(appWidgetId);
        int hDp = (o == null) ? 0 : o.getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_HEIGHT, 0);
        if (hDp <= 0) return 6;
        float fs = ctx.getResources().getConfiguration().fontScale;
        if (fs <= 0) fs = 1f;
        double pitch = Math.max(fontSize * 1.15 + 4.0, 18.0) * fs;
        int n = (int) Math.floor((hDp - 22.0) / pitch);
        return Math.max(1, Math.min(n, MAX_ROWS));
    }

    /** root — разобранный снимок (null = страница ещё не присылала);
     *  fontSize — размер шрифта строк (sp) */
    private static RemoteViews buildRemoteViews(Context ctx, JSONObject root, int maxRows,
                                                int appWidgetId, int fontSize) {
        boolean night = (ctx.getResources().getConfiguration().uiMode
                & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES;
        boolean ru = ctx.getResources().getConfiguration().locale != null
                && ctx.getResources().getConfiguration().locale.getLanguage().startsWith("ru");
        altLayout = !altLayout;
        RemoteViews rv = new RemoteViews(ctx.getPackageName(),
                altLayout ? R.layout.widget_main_alt : R.layout.widget_main);
        rv.setInt(R.id.widget_root, "setBackgroundResource",
                night ? R.drawable.widget_bg_dark : R.drawable.widget_bg_light);
        int textCol = night ? Color.parseColor("#ececec") : Color.parseColor("#212121");
        int mutedCol = night ? Color.parseColor("#9e9e9e") : Color.parseColor("#888888");
        int redCol = night ? Color.parseColor("#ff6b6b") : Color.parseColor("#dc3545");
        int pinRes = night ? R.drawable.widget_pin_dark : R.drawable.widget_pin_light;
        int dotCircleRes = R.drawable.widget_dot_circle;
        int dotSquareRes = R.drawable.widget_dot_square;

        int[] rowIds  = {R.id.row1, R.id.row2, R.id.row3, R.id.row4, R.id.row5,
                R.id.row6, R.id.row7, R.id.row8, R.id.row9, R.id.row10,
                R.id.row11, R.id.row12};
        int[] slotIds = {R.id.slot1, R.id.slot2, R.id.slot3, R.id.slot4, R.id.slot5,
                R.id.slot6, R.id.slot7, R.id.slot8, R.id.slot9, R.id.slot10,
                R.id.slot11, R.id.slot12};
        int[] dotIds  = {R.id.dot1, R.id.dot2, R.id.dot3, R.id.dot4, R.id.dot5,
                R.id.dot6, R.id.dot7, R.id.dot8, R.id.dot9, R.id.dot10,
                R.id.dot11, R.id.dot12};
        int[] pinIds  = {R.id.pin1, R.id.pin2, R.id.pin3, R.id.pin4, R.id.pin5,
                R.id.pin6, R.id.pin7, R.id.pin8, R.id.pin9, R.id.pin10,
                R.id.pin11, R.id.pin12};
        int[] metaIds = {R.id.meta1, R.id.meta2, R.id.meta3, R.id.meta4, R.id.meta5,
                R.id.meta6, R.id.meta7, R.id.meta8, R.id.meta9, R.id.meta10,
                R.id.meta11, R.id.meta12};
        int[] txtIds  = {R.id.txt1, R.id.txt2, R.id.txt3, R.id.txt4, R.id.txt5,
                R.id.txt6, R.id.txt7, R.id.txt8, R.id.txt9, R.id.txt10,
                R.id.txt11, R.id.txt12};
        int[] moreIds = {R.id.more1, R.id.more2, R.id.more3, R.id.more4, R.id.more5,
                R.id.more6, R.id.more7, R.id.more8, R.id.more9, R.id.more10,
                R.id.more11, R.id.more12};

        // клики: фон — просто открыть приложение; строка — на задаче (тот же
        // путь, что тап по пушу: focusTaskId). Data из id экземпляра и индекса
        // строки — часть filterEquals, без неё PendingIntent с общим
        // requestCode переиспользовался бы и extras перетирались бы соседним
        // экземпляром/строкой (урок v1.9.7 про общий requestCode пушей)
        Intent launch = new Intent(ctx, MainActivity.class);
        launch.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        rv.setOnClickPendingIntent(R.id.widget_root,
                PendingIntent.getActivity(ctx, 900, launch,
                        PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));

        // страница ещё не присылала снимок (виджет добавлен до первого
        // запуска приложения после обновления) — подсказка по локали
        if (root == null) {
            showEmpty(ctx, rv, rowIds, slotIds, dotIds, pinIds, metaIds, txtIds, moreIds,
                    maxRows, textCol, fontSize, ru
                    ? "Откройте приложение, чтобы заполнить виджет"
                    : "Open the app to fill the widget");
            return rv;
        }

        String empty = "", idle = "—";
        JSONObject colors = new JSONObject();
        ArrayList<JSONObject> rows = new ArrayList<>();
        try {
            empty = root.optString("empty", "");
            idle = root.optString("idle", "—");
            colors = root.optJSONObject("colors");
            if (colors == null) colors = new JSONObject();
            JSONArray r = root.optJSONArray("rows");
            if (r != null) {
                for (int i = 0; i < r.length(); i++) rows.add(r.getJSONObject(i));
            } else {
                // снимок старой страницы (до 1.12.0): закреплённые + сегодня,
                // даты только у сегодняшних — рендерим как умеем
                JSONArray p = root.optJSONArray("pinned");
                JSONArray t = root.optJSONArray("today");
                if (p != null) for (int i = 0; i < p.length(); i++) {
                    JSONObject row = p.getJSONObject(i);
                    row.put("pinned", true);
                    rows.add(row);
                }
                if (t != null) for (int i = 0; i < t.length(); i++) rows.add(t.getJSONObject(i));
            }
        } catch (Exception ignored) {
            // битый json — рисуем пустой виджет (как старая Reminders-традиция)
        }

        // 1.13.0: строки с прошедшей датой (просрочка, в т.ч. «вчерашние» после
        // полуночи) больше не роняются — показываются с красной меткой (см.
        // bindRow); «+N» считается по факту списка
        String todayStr = todayString();

        int shown = Math.min(rows.size(), maxRows);
        int moreCount = rows.size() - shown;

        if (shown == 0) {
            // пусто вообще: одна строка с открытием приложения. empty из
            // снимка; если активные есть, но в rows ничего не попало — idle
            showEmpty(ctx, rv, rowIds, slotIds, dotIds, pinIds, metaIds, txtIds, moreIds,
                    maxRows, textCol, fontSize, empty.isEmpty() ? idle : empty);
            return rv;
        }

        for (int i = 0; i < maxRows; i++) {
            if (i < shown) {
                String moreText = (i == shown - 1 && moreCount > 0) ? "+" + moreCount : "";
                bindRow(rv, rowIds[i], slotIds[i], dotIds[i], pinIds[i], metaIds[i],
                        txtIds[i], moreIds[i], rows.get(i), colors, textCol, mutedCol, redCol,
                        pinRes, dotCircleRes, dotSquareRes, todayStr, ru, fontSize, moreText);
            } else {
                hideRow(rv, rowIds[i], slotIds[i], dotIds[i], pinIds[i], metaIds[i],
                        txtIds[i], moreIds[i]);
            }
        }

        // клики по показанным строкам — на их задачу
        for (int i = 0; i < shown; i++) {
            String taskId = rows.get(i).optString("id", "");
            if (taskId.isEmpty()) continue;
            Intent focus = new Intent(ctx, MainActivity.class);
            focus.setAction("com.ruz.taskapp.WIDGET_FOCUS");
            focus.setData(Uri.parse("widget://" + appWidgetId + "/" + i));
            focus.putExtra("focusTaskId", taskId);
            rv.setOnClickPendingIntent(rowIds[i],
                    PendingIntent.getActivity(ctx, 200 + i, focus,
                            PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
        }
        return rv;
    }

    /** локальная дата «сегодня» (гггг-мм-дд) — для мета-логики строк */
    private static String todayString() {
        Calendar now = Calendar.getInstance();
        return String.format(Locale.US, "%04d-%02d-%02d",
                now.get(Calendar.YEAR), now.get(Calendar.MONTH) + 1,
                now.get(Calendar.DAY_OF_MONTH));
    }

    /** пустое состояние: одна строка с открытием приложения */
    private static void showEmpty(Context ctx, RemoteViews rv, int[] rowIds, int[] slotIds,
                                  int[] dotIds, int[] pinIds, int[] metaIds, int[] txtIds,
                                  int[] moreIds, int maxRows, int textCol, int fontSize,
                                  String hint) {
        rv.setViewVisibility(rowIds[0], View.VISIBLE);
        rv.setViewVisibility(slotIds[0], View.GONE);
        rv.setViewVisibility(dotIds[0], View.GONE);
        rv.setViewVisibility(pinIds[0], View.GONE);
        rv.setViewVisibility(metaIds[0], View.GONE);
        rv.setViewVisibility(moreIds[0], View.GONE);
        rv.setTextViewText(metaIds[0], "");
        rv.setTextViewText(moreIds[0], "");
        rv.setTextViewText(txtIds[0], hint);
        // 1.13.6: прозрачная заглушка — как в hideRow (защита от пропущенных
        // лаунчером команд скрытия)
        rv.setImageViewResource(dotIds[0], R.drawable.widget_blank);
        rv.setImageViewResource(pinIds[0], R.drawable.widget_blank);
        rv.setTextColor(txtIds[0], textCol);
        rv.setFloat(txtIds[0], "setTextSize", fontSize);
        for (int i = 1; i < maxRows; i++) {
            hideRow(rv, rowIds[i], slotIds[i], dotIds[i], pinIds[i], metaIds[i], txtIds[i], moreIds[i]);
        }
        Intent launch = new Intent(ctx, MainActivity.class);
        launch.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        rv.setOnClickPendingIntent(rowIds[0],
                PendingIntent.getActivity(ctx, 900, launch,
                        PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
    }

    private static void hideRow(RemoteViews rv, int rowId, int slotId, int dotId, int pinId,
                                int metaId, int txtId, int moreId) {
        // ВАЖНО (1.12.1): только именованные константы View.VISIBLE/View.GONE.
        // В коде с 1.11.0 «GONE» был записан литералом 2 (View.GONE = 8!):
        // setViewVisibility(id, 2) расшифровывался как VISIBLE — строки никогда
        // не скрывались (пустой зазор с очищенным текстом), а в 1.12.0 пин
        // (GONE у не-закреплённых) рисовался поверх точки
        rv.setViewVisibility(rowId, View.GONE);
        // содержимое скрываем/чистим и у скрытой строки: если лаунчер
        // пропустит команду, пустые тексты и скрытые дети всё равно не
        // покажут старую строку (1.11.20)
        rv.setViewVisibility(slotId, View.GONE);
        rv.setViewVisibility(dotId, View.GONE);
        rv.setViewVisibility(pinId, View.GONE);
        rv.setViewVisibility(metaId, View.GONE);
        rv.setViewVisibility(moreId, View.GONE);
        rv.setTextViewText(metaId, "");
        rv.setTextViewText(txtId, "");
        rv.setTextViewText(moreId, "");
        // 1.13.6: картинка подменяется на ПРОЗРАЧНУЮ — если лаунчер пропустит
        // setViewVisibility GONE (квирк One UI с командами к надутому дереву),
        // точка/пин всё равно не нарисуются: белый круг «зомби-строки» на
        // скриншоте пользователя был незатинченной белой заливкой круга в
        // скрытом (по замыслу) ряду. bindRow при показе ставит ресурс заново
        rv.setImageViewResource(dotId, R.drawable.widget_blank);
        rv.setImageViewResource(pinId, R.drawable.widget_blank);
    }

    private static void bindRow(RemoteViews rv, int rowId, int slotId, int dotId, int pinId,
                                int metaId, int txtId, int moreId, JSONObject row, JSONObject colors,
                                int textCol, int mutedCol, int redCol, int pinRes,
                                int dotCircleRes, int dotSquareRes, String todayStr, boolean ru,
                                int fontSize, String moreText) {
        rv.setViewVisibility(rowId, View.VISIBLE);
        rv.setViewVisibility(slotId, View.VISIBLE);
        boolean pinned = row.optBoolean("pinned");
        rv.setViewVisibility(dotId, pinned ? View.GONE : View.VISIBLE);
        rv.setViewVisibility(pinId, pinned ? View.VISIBLE : View.GONE);
        if (pinned) {
            rv.setImageViewResource(pinId, pinRes);
        } else {
            // 1.13.0: форма точки как в календаре приложения — круг у
            // дедлайна, квадрат у повтора (rep); цвет — setColorFilter'ом
            // (заливка вектора белая). ImageView хранит прошлый фильтр —
            // цвет ставится на каждый бинд безусловно
            rv.setImageViewResource(dotId, row.optBoolean("rep") ? dotSquareRes : dotCircleRes);
            String color = row.optString("color", "none");
            String hex = colors.optString(color, "#adb5bd");
            try {
                rv.setInt(dotId, "setColorFilter", Color.parseColor(hex));
            } catch (Exception ignored) {
                rv.setInt(dotId, "setColorFilter", Color.GRAY);
            }
        }
        // 1.13.0: размер текста под настройку страницы («Размер шрифта»);
        // мета/«+N» на шаг меньше текста
        rv.setFloat(txtId, "setTextSize", fontSize);
        rv.setFloat(metaId, "setTextSize", Math.max(9, fontSize - 1));
        rv.setFloat(moreId, "setTextSize", Math.max(9, fontSize - 1));
        // мета: сегодня — время (просрочка «od» — красным), прошедшая дата —
        // метка дня КРАСНЫМ (просрочка, 1.13.0; и для старых снимков без od),
        // будущее — метка дня приглушённым цветом; закреплённая без даты —
        // без меты, как раньше
        String date = row.optString("date", "");
        String meta = "";
        int metaCol = mutedCol;
        if (!date.isEmpty()) {
            int cmp = date.compareTo(todayStr);
            if (cmp == 0) {
                meta = row.optString("time", "");
                metaCol = row.optBoolean("od") ? redCol : textCol;
            } else if (cmp < 0) {
                meta = dayLabel(date, ru);
                metaCol = redCol;
            } else {
                meta = dayLabel(date, ru);
                metaCol = mutedCol;
            }
        }
        if (meta.isEmpty()) {
            rv.setViewVisibility(metaId, View.GONE);
            rv.setTextViewText(metaId, "");
        } else {
            rv.setViewVisibility(metaId, View.VISIBLE);
            rv.setTextViewText(metaId, meta);
            rv.setTextColor(metaId, metaCol);
        }
        rv.setTextViewText(txtId, row.optString("text", ""));
        rv.setTextColor(txtId, textCol);
        if (moreText.isEmpty()) {
            rv.setViewVisibility(moreId, View.GONE);
            rv.setTextViewText(moreId, "");
        } else {
            rv.setViewVisibility(moreId, View.VISIBLE);
            rv.setTextViewText(moreId, moreText);
            rv.setTextColor(moreId, mutedCol);
        }
    }

    /** метка дня строки по локали устройства: «Завтра»/«Tomorrow» для
     *  следующего дня, иначе «Сб, 24.11» (в т.ч. для прошедших дат) */
    private static String dayLabel(String date, boolean ru) {
        try {
            SimpleDateFormat in = new SimpleDateFormat("yyyy-MM-dd", Locale.US);
            in.setLenient(false);
            Date d = in.parse(date);
            if (d == null) return "";
            Calendar that = Calendar.getInstance();
            that.setTime(d);
            Calendar today = Calendar.getInstance();
            zeroTime(today);
            zeroTime(that);
            long diff = Math.round((that.getTimeInMillis() - today.getTimeInMillis()) / 86400000.0);
            if (diff == 1) return ru ? "Завтра" : "Tomorrow";
            Locale loc = ru ? new Locale("ru") : Locale.getDefault();
            String dow = new SimpleDateFormat("EEE", loc).format(d);
            dow = Character.toUpperCase(dow.charAt(0)) + dow.substring(1);
            return dow + ", " + new SimpleDateFormat("d.MM", loc).format(d);
        } catch (Exception e) {
            return "";
        }
    }

    private static void zeroTime(Calendar c) {
        c.set(Calendar.HOUR_OF_DAY, 0);
        c.set(Calendar.MINUTE, 0);
        c.set(Calendar.SECOND, 0);
        c.set(Calendar.MILLISECOND, 0);
    }
}
