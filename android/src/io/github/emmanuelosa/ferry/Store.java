package io.github.emmanuelosa.ferry;

import android.content.Context;
import android.content.SharedPreferences;
import android.database.Cursor;
import android.net.Uri;
import android.provider.OpenableColumns;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** The PCs this phone is connected to, kept in the app's private storage. */
final class Store {
    static final class Pc {
        final String key, token;
        final int port;
        volatile String host, name;
        Pc(String key, String host, int port, String token, String name) { this.key = key; this.host = host; this.port = port; this.token = token; this.name = name; }
    }

    private static List<Pc> pcs;

    private static SharedPreferences file(Context c) { return c.getApplicationContext().getSharedPreferences("ferry", Context.MODE_PRIVATE); }

    static synchronized List<Pc> pcs(Context c) {
        if (pcs != null) return pcs;
        pcs = new CopyOnWriteArrayList<>();
        try {
            JSONArray all = new JSONArray(file(c).getString("pcs", "[]"));
            for (int i = 0; i < all.length(); i++) {
                JSONObject o = all.getJSONObject(i);
                pcs.add(new Pc(o.getString("key"), o.getString("host"), o.getInt("port"), o.getString("token"), o.getString("name")));
            }
        } catch (JSONException e) { pcs.clear(); }
        return pcs;
    }

    static synchronized void save(Context c) {
        JSONArray all = new JSONArray();
        try {
            for (Pc p : pcs(c)) all.put(new JSONObject().put("key", p.key).put("host", p.host).put("port", p.port).put("token", p.token).put("name", p.name));
        } catch (JSONException e) { return; }
        file(c).edit().putString("pcs", all.toString()).apply();
    }

    static Pc find(Context c, String key) { for (Pc p : pcs(c)) if (p.key.equals(key)) return p; return null; }

    static void put(Context c, Pc pc) { remove(c, pc.key); pcs(c).add(pc); save(c); }

    static void remove(Context c, String key) { pcs(c).removeIf(p -> p.key.equals(key)); save(c); }

    static boolean on(Context c) { return file(c).getBoolean("on", true); }
    static void on(Context c, boolean on) { file(c).edit().putBoolean("on", on).apply(); }

    static String nameOf(Context c, Uri uri) {
        try (Cursor q = c.getContentResolver().query(uri, new String[] {OpenableColumns.DISPLAY_NAME}, null, null, null)) {
            if (q != null && q.moveToFirst() && q.getString(0) != null) return q.getString(0);
        } catch (RuntimeException e) { /* Not every app can say. */ }
        String last = uri.getLastPathSegment();
        return last == null ? "File" : last.substring(last.lastIndexOf('/') + 1);
    }
}
