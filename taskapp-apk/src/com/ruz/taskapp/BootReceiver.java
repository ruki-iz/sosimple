package com.ruz.taskapp;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

/**
 * Будильники не переживают перезагрузку и обновление пакета —
 * расписание лежит в файле (Reminders), здесь восстанавливаем его.
 */
public class BootReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        String action = intent.getAction();
        // перезагрузка: будильники и уведомления не пережили её — расписание
        // восстанавливается с догоном пропущенного (Reminders, 1.17.0);
        // обновление пакета уведомления не стирает — только будильники
        if (Intent.ACTION_BOOT_COMPLETED.equals(action)) {
            Reminders.rescheduleAll(context.getApplicationContext(), true);
        } else if (Intent.ACTION_MY_PACKAGE_REPLACED.equals(action)) {
            Reminders.rescheduleAll(context.getApplicationContext(), false);
        }
    }
}
