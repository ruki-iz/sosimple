package com.ruz.taskapp;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/** будильник сработал: показать уведомление (с кнопкой «Подтвердить» у повторов) */
public class ReminderReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        Reminders.notifyReminder(context,
                intent.getIntExtra("notifId", 0),
                intent.getStringExtra("title"),
                intent.getStringExtra("text"),
                intent.getStringExtra("taskId"),
                intent.getStringExtra("slotTs"),
                intent.getStringExtra("confirmLabel"));
    }
}
