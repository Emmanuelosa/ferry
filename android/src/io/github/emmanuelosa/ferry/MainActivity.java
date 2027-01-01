package io.github.emmanuelosa.ferry;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.content.res.ColorStateList;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.PowerManager;
import android.provider.Settings;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import org.json.JSONException;

/** The app's one screen: the connection, what the PC may do, and what is moving. */
public final class MainActivity extends Activity {
    private static final int PICK = 1, STORAGE = 2, NOTES = 3;
    private final Handler clock = new Handler(Looper.getMainLooper());
    private LinearLayout page;
    private String shown = "", problem = "";
    private boolean pairing;
    /** Shared from another app before a PC was connected or chosen. */
    private List<Uri> toSend;

    @Override protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        page = new LinearLayout(this);
        page.setOrientation(LinearLayout.VERTICAL);
        page.setPadding(dp(12), dp(12), dp(12), dp(24));
        ScrollView scroll = new ScrollView(this);
        scroll.addView(page);
        setContentView(scroll);
        if (saved == null) open(getIntent());
    }

    @Override protected void onNewIntent(Intent intent) { super.onNewIntent(intent); open(intent); }

    @Override protected void onStart() {
        super.onStart();
        LinkService.start(this);
        LinkService.watcher = this::draw;
        tick();
    }

    /** Coming back from Settings, where access may have been turned on. */
    @Override protected void onResume() { super.onResume(); draw(); }

    @Override protected void onStop() { super.onStop(); LinkService.watcher = null; clock.removeCallbacksAndMessages(null); }

    private void tick() { draw(); clock.postDelayed(this::tick, 700); }

    private void open(Intent intent) {
        String action = intent.getAction();
        if (Intent.ACTION_VIEW.equals(action) && intent.getData() != null) connect(intent.getData());
        List<Uri> files = new ArrayList<>();
        if (Intent.ACTION_SEND.equals(action)) { Uri one = intent.getParcelableExtra(Intent.EXTRA_STREAM); if (one != null) files.add(one); }
        if (Intent.ACTION_SEND_MULTIPLE.equals(action)) { List<Uri> many = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM); if (many != null) files.addAll(many); }
        if (!files.isEmpty()) { toSend = files; LinkService.start(this); clock.postDelayed(this::sendNow, 300); }
    }

    private void connect(Uri link) {
        pairing = true;
        problem = "";
        draw();
        Store.Pc before = link.getQueryParameter("k") == null ? null : Store.find(this, link.getQueryParameter("k"));
        new Thread(() -> {
            String error = "";
            try {
                Store.put(this, Link.pair(link, phoneName(), before == null ? null : before.token));
                Store.on(this, true);
            } catch (Link.Refused e) { error = "That code was already used or has expired. Scan the code on the PC again, then tap Connect the app."; }
            catch (IOException | JSONException e) { error = "Couldn't reach the PC. Check that this phone is on the same Wi-Fi and that Ferry is open there."; }
            String said = error;
            runOnUiThread(() -> { pairing = false; problem = said; LinkService.start(this); draw(); if (said.isEmpty()) askForNotes(); });
        }).start();
    }

    private String phoneName() {
        String name = Settings.Global.getString(getContentResolver(), Settings.Global.DEVICE_NAME);
        return name == null || name.trim().isEmpty() ? Build.MODEL : name;
    }

    private void askForNotes() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(new String[] {Manifest.permission.POST_NOTIFICATIONS}, NOTES);
    }

    private void allowFiles() {
        if (Build.VERSION.SDK_INT < 30) { requestPermissions(new String[] {Manifest.permission.WRITE_EXTERNAL_STORAGE}, STORAGE); return; }
        try { startActivity(new Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:" + getPackageName()))); }
        catch (ActivityNotFoundException e) { startActivity(new Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION)); }
    }

    private boolean unrestricted() { return getSystemService(PowerManager.class).isIgnoringBatteryOptimizations(getPackageName()); }

    private void allowBattery() {
        try { startActivity(new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:" + getPackageName()))); }
        catch (ActivityNotFoundException e) { startActivity(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)); }
    }

    private void pickFiles() {
        startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*").addCategory(Intent.CATEGORY_OPENABLE).putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true), PICK);
    }

    @Override protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request != PICK || result != RESULT_OK || data == null) return;
        toSend = new ArrayList<>();
        if (data.getClipData() != null) for (int i = 0; i < data.getClipData().getItemCount(); i++) toSend.add(data.getClipData().getItemAt(i).getUri());
        else if (data.getData() != null) toSend.add(data.getData());
        sendNow();
    }

    private void sendNow() {
        List<Uri> files = toSend;
        toSend = null;
        if (files == null || files.isEmpty()) return;
        List<Link> all = new ArrayList<>(LinkService.links.values());
        if (all.isEmpty()) { problem = "Connect this phone to a PC first, then send the files again."; draw(); return; }
        if (all.size() == 1) { all.get(0).send(files); return; }
        String[] names = new String[all.size()];
        for (int i = 0; i < names.length; i++) names[i] = all.get(i).pc.name;
        new AlertDialog.Builder(this).setTitle("Send to").setItems(names, (d, i) -> all.get(i).send(files)).show();
    }

    private void forget(Store.Pc pc) {
        new AlertDialog.Builder(this).setTitle("Remove " + pc.name + "?").setMessage("It can no longer view this phone's files. To connect again, scan the code on the PC.")
            .setNegativeButton("Keep", null).setPositiveButton("Remove", (d, i) -> {
                Store.remove(this, pc.key);
                if (Store.pcs(this).isEmpty()) stopService(new Intent(this, LinkService.class)); else LinkService.start(this);
                draw();
            }).show();
    }

    // ---- Drawing ----

    private void draw() {
        List<Store.Pc> pcs = Store.pcs(this);
        boolean on = Store.on(this), files = Files.allowed(this), battery = unrestricted();
        List<Object[]> moves = new ArrayList<>();
        StringBuilder now = new StringBuilder().append(on).append(files).append(battery).append(pairing).append(problem);
        for (Store.Pc p : pcs) {
            Link l = LinkService.links.get(p.key);
            now.append(p.key).append(p.name).append(l == null ? "" : l.online + "" + l.removed + l.tried);
            if (l != null) for (Link.Move m : l.moves.values()) { moves.add(new Object[] {l, m}); now.append(m.id).append(m.done).append(m.state); }
        }
        if (now.toString().equals(shown)) return;
        shown = now.toString();
        moves.sort((a, b) -> Long.compare(((Link.Move) b[1]).at, ((Link.Move) a[1]).at));
        page.removeAllViews();

        LinearLayout top = tile(R.color.inv);
        top.addView(text(pairing ? "Connecting…" : pcs.isEmpty() ? "Connect to your PC" : on ? LinkService.status() : "Disconnected", 27, R.color.invInk, true));
        if (!problem.isEmpty()) top.addView(under(text(problem, 16, R.color.invSoft, false), 8));
        else if (pcs.isEmpty()) top.addView(under(text("In Ferry on your PC, turn on Phone link and scan the code with this phone's camera. On the page that opens, tap Connect the app.", 16, R.color.invSoft, false), 8));
        else if (on && !LinkService.connected()) top.addView(under(text("Keep Ferry open on the PC, and this phone on the same Wi-Fi.", 16, R.color.invSoft, false), 8));
        else if (on) top.addView(under(text("You can turn the screen off. Files from the PC are saved in Download/Ferry.", 16, R.color.invSoft, false), 8));
        else top.addView(under(text("Your PC can't view this phone's files until you connect again.", 16, R.color.invSoft, false), 8));
        if (!pcs.isEmpty()) {
            LinearLayout row = new LinearLayout(this);
            if (on) {
                row.addView(grow(button("Send files", R.color.invInk, R.color.inv, v -> pickFiles())));
                row.addView(space(8));
                row.addView(grow(button("Disconnect", R.color.invRaise, R.color.invInk, v -> { Store.on(this, false); stopService(new Intent(this, LinkService.class)); draw(); })));
            } else row.addView(grow(button("Connect", R.color.invInk, R.color.inv, v -> { Store.on(this, true); LinkService.start(this); draw(); })));
            top.addView(under(row, 20));
        }

        if (!files) ask("Let your PC view this phone's files", "Turn on access to all files. Without it, your PC can't see any folder. Ferry only copies: it can't delete or change your files.", "Allow", v -> allowFiles());
        if (!battery && !pcs.isEmpty()) ask("Stay connected with the screen off", "Some phones stop apps to save power. Let Ferry keep running in the background.", "Allow", v -> allowBattery());

        if (!pcs.isEmpty()) {
            LinearLayout box = tile(R.color.tile);
            box.addView(text("PCs", 17, R.color.ink, true));
            for (Store.Pc p : pcs) {
                Link l = LinkService.links.get(p.key);
                String state = l != null && l.removed ? "Removed on the PC. Scan its code to connect again." : !on ? "Disconnected" : l != null && l.online ? "Connected" : l == null || !l.tried ? "Connecting…" : "Not found. Is Ferry open there, on the same Wi-Fi?";
                box.addView(row(p.name, state, false, "Remove", v -> forget(p)));
            }
        }
        if (!moves.isEmpty()) {
            LinearLayout box = tile(R.color.tile);
            box.addView(text("Transfers", 17, R.color.ink, true));
            for (Object[] o : moves.subList(0, Math.min(20, moves.size()))) {
                Link l = (Link) o[0];
                Link.Move m = (Link.Move) o[1];
                int part = m.total == 0 ? 0 : (int) Math.max(0, Math.min(1000, m.done.get() * 1000 / m.total));
                box.addView(row(m.title, m.over ? m.state : (m.toPc ? "Copying to " : "Copying from ") + l.pc.name + ", " + part / 10 + "%", m.over && m.state.endsWith("."), m.over ? null : "Cancel", v -> l.cancel(m)));
                if (m.over) continue;
                ProgressBar bar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
                bar.setMax(1000);
                bar.setProgress(part);
                bar.setProgressTintList(ColorStateList.valueOf(getColor(R.color.ink)));
                box.addView(bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(6)));
            }
        }
    }

    private void ask(String title, String why, String button, View.OnClickListener tap) {
        LinearLayout box = tile(R.color.tile);
        box.addView(text(title, 17, R.color.ink, true));
        box.addView(under(text(why, 16, R.color.soft, false), 6));
        box.addView(under(button(button, R.color.ink, R.color.tile, tap), 16));
    }

    private int dp(float v) { return Math.round(v * getResources().getDisplayMetrics().density); }

    private LinearLayout tile(int color) {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setPadding(dp(20), dp(20), dp(20), dp(20));
        box.setBackground(round(color, 26));
        LinearLayout.LayoutParams at = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        at.bottomMargin = dp(12);
        page.addView(box, at);
        return box;
    }

    private GradientDrawable round(int color, int radius) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(getColor(color));
        d.setCornerRadius(dp(radius));
        return d;
    }

    private TextView text(String s, int size, int color, boolean bold) {
        TextView t = new TextView(this);
        t.setText(s);
        t.setTextSize(size);
        t.setTextColor(getColor(color));
        if (bold) t.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return t;
    }

    private TextView button(String s, int back, int ink, View.OnClickListener tap) {
        TextView b = text(s, 16, ink, true);
        b.setGravity(Gravity.CENTER);
        b.setPadding(dp(18), dp(13), dp(18), dp(13));
        b.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33888888), round(back, 99), null));
        b.setOnClickListener(tap);
        b.setAccessibilityDelegate(new View.AccessibilityDelegate() {
            @Override public void onInitializeAccessibilityNodeInfo(View v, android.view.accessibility.AccessibilityNodeInfo info) { super.onInitializeAccessibilityNodeInfo(v, info); info.setClassName("android.widget.Button"); }
        });
        return b;
    }

    private View row(String title, String sub, boolean bad, String button, View.OnClickListener tap) {
        LinearLayout row = new LinearLayout(this);
        row.setGravity(Gravity.CENTER_VERTICAL);
        LinearLayout words = new LinearLayout(this);
        words.setOrientation(LinearLayout.VERTICAL);
        TextView name = text(title, 16, R.color.ink, false);
        name.setMaxLines(2);
        name.setEllipsize(TextUtils.TruncateAt.MIDDLE);
        words.addView(name);
        words.addView(text(sub, 14, bad ? R.color.bad : R.color.soft, false));
        row.addView(words, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        if (button != null) { row.addView(space(12)); row.addView(button(button, R.color.raise, R.color.ink, tap)); }
        return under(row, 14);
    }

    private View under(View v, int gap) {
        LinearLayout.LayoutParams at = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        at.topMargin = dp(gap);
        v.setLayoutParams(at);
        return v;
    }

    private View grow(View v) { v.setLayoutParams(new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1)); return v; }
    private View space(int width) { View v = new View(this); v.setLayoutParams(new LinearLayout.LayoutParams(dp(width), 1)); return v; }
}
