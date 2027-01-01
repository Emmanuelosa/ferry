package io.github.emmanuelosa.ferry;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.graphics.drawable.Icon;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;

/** Keeps the connections alive with the screen off. Android requires the notification that goes with it. */
public final class LinkService extends Service {
    static final String STOP = "stop";
    /** By the PC's fingerprint. Empty while the service is off. */
    static final Map<String, Link> links = new ConcurrentHashMap<>();
    static volatile Runnable watcher;
    private static volatile LinkService running;
    private static final Handler main = new Handler(Looper.getMainLooper());

    private PowerManager.WakeLock awake;
    private WifiManager.WifiLock wifi;
    private WifiManager.MulticastLock multicast;

    static void start(Context c) {
        if (Store.on(c) && !Store.pcs(c).isEmpty()) c.startForegroundService(new Intent(c, LinkService.class));
    }

    /** Something worth showing changed. */
    static void changed() {
        main.post(() -> {
            LinkService s = running;
            if (s != null) s.update();
            Runnable w = watcher;
            if (w != null) w.run();
        });
    }

    @Override public void onCreate() {
        super.onCreate();
        NotificationChannel channel = new NotificationChannel("link", "Connection to your PC", NotificationManager.IMPORTANCE_LOW);
        channel.setShowBadge(false);
        getSystemService(NotificationManager.class).createNotificationChannel(channel);
        awake = getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "ferry:link");
        WifiManager w = (WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE);
        // Full Wi-Fi speed, only while files are moving.
        wifi = w.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "ferry:move");
        multicast = w.createMulticastLock("ferry:find");
        wifi.setReferenceCounted(false);
        multicast.setReferenceCounted(false);
        awake.setReferenceCounted(false);
    }

    @Override public int onStartCommand(Intent intent, int flags, int id) {
        boolean off = intent != null && STOP.equals(intent.getAction());
        if (off) Store.on(this, false);
        try {
            if (Build.VERSION.SDK_INT >= 29) startForeground(1, note(), ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE);
            else startForeground(1, note());
        } catch (IllegalStateException | SecurityException e) { stopSelf(); return START_NOT_STICKY; }
        if (off || Store.pcs(this).isEmpty()) { stopSelf(); return START_NOT_STICKY; }
        running = this;
        awake.acquire();
        for (Link l : links.values()) {
            Store.Pc now = Store.find(this, l.pc.key);
            if (now != l.pc) { links.remove(l.pc.key); l.stop(); }
        }
        for (Store.Pc p : Store.pcs(this)) if (!links.containsKey(p.key)) { Link l = new Link(getApplicationContext(), p); links.put(p.key, l); l.start(); }
        update();
        return START_STICKY;
    }

    @Override public void onDestroy() {
        running = null;
        for (Link l : links.values()) l.stop();
        links.clear();
        awake.release();
        wifi.release();
        multicast.release();
        changed();
        super.onDestroy();
    }

    @Override public IBinder onBind(Intent intent) { return null; }

    private void update() {
        boolean busy = false, lost = false;
        for (Link l : links.values()) { busy |= l.busy(); lost |= !l.online; }
        if (busy) wifi.acquire(); else wifi.release();
        if (lost) multicast.acquire(); else multicast.release();
        getSystemService(NotificationManager.class).notify(1, note());
    }

    static boolean connected() { for (Link l : links.values()) if (l.online) return true; return false; }

    static String status() {
        List<String> on = new ArrayList<>(), off = new ArrayList<>();
        for (Link l : links.values()) (l.online ? on : off).add(l.pc.name);
        if (!on.isEmpty()) return "Connected to " + String.join(" and ", on);
        return off.isEmpty() ? "Connecting…" : "Looking for " + String.join(" and ", off);
    }

    private Notification note() {
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stop = PendingIntent.getService(this, 1, new Intent(this, LinkService.class).setAction(STOP), PendingIntent.FLAG_IMMUTABLE);
        Notification.Builder b = new Notification.Builder(this, "link").setSmallIcon(R.drawable.note).setContentTitle(status())
            .setContentText("Your PC can view and copy this phone's files.").setContentIntent(open).setOngoing(true).setShowWhen(false)
            .addAction(new Notification.Action.Builder((Icon) null, "Disconnect", stop).build());
        if (Build.VERSION.SDK_INT >= 31) b.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE);
        return b.build();
    }
}
