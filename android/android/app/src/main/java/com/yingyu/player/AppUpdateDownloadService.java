package com.yingyu.player;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.os.IBinder;
import android.os.PowerManager;
import java.lang.ref.WeakReference;
import java.util.concurrent.TimeUnit;

/** Keeps the user-started transfer running while the app is in the background. */
public final class AppUpdateDownloadService extends Service {
    private static final String CHANNEL = "app_update_download";
    private static final int NOTIFICATION_ID = 4211;
    private static WeakReference<AppUpdateBridge> bridge = new WeakReference<>(null);
    private PowerManager.WakeLock wakeLock;

    static void bind(AppUpdateBridge target) {
        bridge = new WeakReference<>(target);
    }

    static void unbind(AppUpdateBridge target) {
        if (bridge.get() == target) bridge.clear();
    }

    @Override public IBinder onBind(Intent intent) { return null; }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        AppUpdateBridge target = bridge.get();
        String version = intent == null ? null : intent.getStringExtra("version");
        if (target == null || version == null) {
            stopSelf(startId);
            return START_NOT_STICKY;
        }
        try {
            var notifications = getSystemService(NotificationManager.class);
            notifications.createNotificationChannel(new NotificationChannel(
                CHANNEL, "应用更新下载", NotificationManager.IMPORTANCE_LOW));
            var notification = new Notification.Builder(this, CHANNEL)
                .setSmallIcon(android.R.drawable.stat_sys_download)
                .setContentTitle("正在下载映屿 " + version)
                .setContentText("打开映屿查看进度或暂停下载")
                .setOngoing(true)
                .setProgress(0, 0, true);
            Intent launch = getPackageManager().getLaunchIntentForPackage(getPackageName());
            if (launch != null) {
                notification.setContentIntent(PendingIntent.getActivity(
                    this, 0, launch, PendingIntent.FLAG_IMMUTABLE));
            }
            startForeground(NOTIFICATION_ID, notification.build());
            if (wakeLock == null) {
                var power = getSystemService(PowerManager.class);
                wakeLock = power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,
                    getPackageName() + ":app-update");
                wakeLock.setReferenceCounted(false);
                wakeLock.acquire(TimeUnit.HOURS.toMillis(2));
            }
            target.downloadServiceReady();
        } catch (RuntimeException failure) {
            target.downloadServiceStopped();
            stopSelf(startId);
        }
        return START_NOT_STICKY;
    }

    @Override public void onTimeout(int startId, int fgsType) {
        AppUpdateBridge target = bridge.get();
        if (target != null) target.downloadServiceStopped();
        stopSelf();
    }

    @Override public void onDestroy() {
        if (wakeLock != null && wakeLock.isHeld()) wakeLock.release();
        stopForeground(STOP_FOREGROUND_REMOVE);
        super.onDestroy();
    }
}
