package io.github.emmanuelosa.ferry;

import android.content.Context;
import android.content.res.AssetFileDescriptor;
import android.media.MediaScannerConnection;
import android.net.Uri;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.MulticastSocket;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocketFactory;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.json.JSONTokener;

/** The connection to one PC. It keeps one request open there, and the PC answers it when it wants something. */
final class Link {
    static final int LANES = 4, BLOCK = 1 << 18;

    /** The PC answered, but not with what was asked for. */
    static final class Refused extends IOException {
        final int status;
        Refused(int status) { super("The PC answered " + status); this.status = status; }
    }

    static final class Move {
        final String id, title;
        final boolean toPc;
        final long total, at = System.currentTimeMillis();
        final AtomicLong done = new AtomicLong();
        volatile String state = "";
        volatile boolean over;
        Move(String id, String title, boolean toPc, long total) { this.id = id; this.title = title; this.toPc = toPc; this.total = total; }
        void end(String how) { if (!over) { state = how; over = true; } }
    }

    interface Source { InputStream open(long offset) throws IOException; }

    final Context context;
    final Store.Pc pc;
    final Map<String, Move> moves = new ConcurrentHashMap<>();
    private final SSLSocketFactory ssl;
    private final ExecutorService work = Executors.newCachedThreadPool();
    private final Set<Integer> asked = ConcurrentHashMap.newKeySet();
    private volatile HttpURLConnection waiting;
    volatile boolean online, stopped, removed;
    /** Whether the first attempt is over, so "not found" isn't shown too early. */
    volatile boolean tried;

    Link(Context context, Store.Pc pc) {
        this.context = context;
        this.pc = pc;
        ssl = pinned(pc.key);
    }

    void start() { new Thread(this::run, "Ferry " + pc.name).start(); }

    void stop() {
        stopped = true;
        online = false;
        for (Move m : moves.values()) m.end("Stopped");
        HttpURLConnection c = waiting;
        work.execute(() -> {
            if (c != null) c.disconnect();
            try { ask("POST", "bye", null, 3000); } catch (IOException | JSONException e) { /* The PC notices by itself. */ }
            work.shutdown();
        });
    }

    boolean busy() { for (Move m : moves.values()) if (!m.over) return true; return false; }

    // ---- Waiting for the PC ----

    private void run() {
        int version = 0, failed = 0;
        while (!stopped) {
            try {
                JSONObject now = (JSONObject) ask("GET", "next?v=" + version, null, 35_000);
                version = now.getInt("version");
                failed = 0;
                tried = true;
                if (!online) { online = true; LinkService.changed(); }
                String name = now.getString("deviceName");
                if (!name.equals(pc.name)) { pc.name = name; Store.save(context); LinkService.changed(); }
                take(now);
            } catch (Refused e) {
                if (e.status == 404) { removed = true; online = false; LinkService.changed(); return; }
                pause(2000);
            } catch (IOException | JSONException | RuntimeException e) {
                if (stopped) return;
                // One dropped request is normal when the phone changes network.
                if (failed > 0) tried = true;
                if (++failed > 1 && online) { online = false; LinkService.changed(); }
                version = 0;
                if (failed > 2) search(); else pause(500);
            }
        }
    }

    /** The PC's address can change. Ferry on the PC announces itself, so wait a little for that. */
    private void search() {
        try (MulticastSocket socket = new MulticastSocket(48619)) {
            socket.setSoTimeout(7000);
            try { socket.joinGroup(InetAddress.getByName("239.77.48.19")); } catch (IOException e) { /* Broadcasts still arrive. */ }
            DatagramPacket packet = new DatagramPacket(new byte[2048], 2048);
            long end = System.currentTimeMillis() + 7000;
            while (!stopped && System.currentTimeMillis() < end) {
                packet.setLength(2048);
                socket.receive(packet);
                JSONObject b = new JSONObject(new String(packet.getData(), 0, packet.getLength(), StandardCharsets.UTF_8));
                if (!pc.key.equals(b.optString("id"))) continue;
                String host = packet.getAddress().getHostAddress();
                // The fingerprint is checked on every connection, so a false announcement leads nowhere.
                if (host != null && !host.equals(pc.host)) { pc.host = host; Store.save(context); } else pause(1500);
                return;
            }
        } catch (IOException | JSONException e) { pause(1000); }
    }

    static void pause(long ms) { try { Thread.sleep(ms); } catch (InterruptedException e) { Thread.currentThread().interrupt(); } }

    private void take(JSONObject now) throws JSONException {
        JSONArray asks = now.getJSONArray("asks");
        for (int i = 0; i < asks.length(); i++) {
            JSONObject a = asks.getJSONObject(i);
            if (asked.add(a.getInt("id"))) work.execute(() -> answer(a));
        }
        for (String kind : new String[] {"send", "receive"}) {
            JSONArray list = now.getJSONArray(kind);
            for (int i = 0; i < list.length(); i++) {
                JSONObject t = list.getJSONObject(i);
                Move m = new Move(t.getString("id"), t.getString("title"), kind.equals("send"), t.getLong("total"));
                if (moves.putIfAbsent(m.id, m) != null) continue;
                work.execute(() -> { if (m.toPc) sendWanted(m); else receive(m); });
            }
        }
    }

    private void answer(JSONObject a) {
        try {
            JSONObject reply = new JSONObject();
            try {
                JSONArray paths = a.getJSONArray("paths");
                if (a.getString("kind").equals("list")) reply.put("items", Files.list(context, paths.getString(0)));
                else if (a.getString("kind").equals("find")) reply.put("files", Files.find(context, paths));
                else reply.put("error", "Update the Ferry app on the phone.");
            } catch (IOException e) { reply.put("error", e.getMessage()); }
            ask("POST", "reply/" + a.getInt("id"), reply, 60_000);
        } catch (IOException | JSONException e) {
            // The PC still has the question, and repeats it.
            asked.remove(a.optInt("id"));
        }
    }

    // ---- Phone to PC ----

    private void sendWanted(Move m) {
        try {
            JSONArray want = (JSONArray) retry("GET", "want/" + m.id, null);
            List<Source> sources = new ArrayList<>();
            List<Long> sizes = new ArrayList<>();
            List<String> names = new ArrayList<>();
            for (int i = 0; i < want.length(); i++) {
                File f = Files.check(context, want.getString(i));
                sources.add(offset -> { FileInputStream in = new FileInputStream(f); in.getChannel().position(offset); return in; });
                sizes.add(f.length());
                names.add(f.getName());
            }
            upload(m, sources, sizes, names);
        } catch (IOException | JSONException e) { fail(m, e); }
    }

    /** Sends files that the person picked or shared on the phone. */
    void send(List<Uri> uris) {
        work.execute(() -> {
            Move m = new Move("new" + System.nanoTime(), "Files", true, 0);
            try {
                JSONArray list = new JSONArray();
                List<Source> sources = new ArrayList<>();
                List<Long> sizes = new ArrayList<>();
                List<String> names = new ArrayList<>();
                Map<String, Integer> used = new HashMap<>();
                long total = 0;
                for (Uri uri : uris) {
                    String name = Files.clean(Store.nameOf(context, uri));
                    int n = used.merge(name, 1, Integer::sum);
                    if (n > 1) name = Files.numbered(name, n, false);
                    long size = measure(uri);
                    sources.add(offset -> open(uri, offset));
                    sizes.add(size);
                    names.add(name);
                    total += size;
                    list.put(new JSONObject().put("path", name).put("size", size));
                }
                JSONObject made = (JSONObject) retry("POST", "up", list);
                m = new Move(made.getString("id"), names.get(0) + (names.size() > 1 ? " and " + (names.size() - 1) + " more" : ""), true, total);
                moves.put(m.id, m);
                if (!made.isNull("error")) { m.end(made.getString("error")); LinkService.changed(); return; }
                upload(m, sources, sizes, names);
            } catch (IOException | JSONException | SecurityException e) { moves.put(m.id, m); fail(m, e); }
        });
    }

    private InputStream open(Uri uri, long offset) throws IOException {
        InputStream in = context.getContentResolver().openInputStream(uri);
        if (in == null) throw new FileNotFoundException();
        for (long left = offset; left > 0;) {
            long n = in.skip(left);
            if (n <= 0) { in.close(); throw new IOException("short"); }
            left -= n;
        }
        return in;
    }

    private long measure(Uri uri) throws IOException {
        try (AssetFileDescriptor d = context.getContentResolver().openAssetFileDescriptor(uri, "r")) {
            if (d != null && d.getLength() >= 0) return d.getLength();
        } catch (FileNotFoundException e) { /* Some apps only offer a stream. */ }
        long size = 0;
        try (InputStream in = open(uri, 0)) {
            byte[] buffer = new byte[BLOCK];
            for (int n; (n = in.read(buffer)) > 0;) size += n;
        }
        return size;
    }

    private interface Job { void run(int index) throws IOException, JSONException; }

    /** Several files at a time, which makes many small photos much quicker. */
    private void lanes(Move m, int count, Job job) throws IOException, JSONException {
        AtomicInteger next = new AtomicInteger();
        Exception[] problem = new Exception[1];
        Thread[] lanes = new Thread[Math.min(LANES, count)];
        LinkService.changed();
        for (int l = 0; l < lanes.length; l++) {
            lanes[l] = new Thread(() -> {
                try { for (int i; !m.over && problem[0] == null && (i = next.getAndIncrement()) < count;) job.run(i); }
                catch (IOException | JSONException | RuntimeException e) { synchronized (problem) { if (problem[0] == null) problem[0] = e; } }
            });
            lanes[l].start();
        }
        for (Thread t : lanes) try { t.join(); } catch (InterruptedException e) { Thread.currentThread().interrupt(); }
        if (problem[0] instanceof IOException) throw (IOException) problem[0];
        if (problem[0] != null) throw new IOException("Something went wrong on the phone.");
    }

    private void upload(Move m, List<Source> sources, List<Long> sizes, List<String> names) throws IOException, JSONException {
        lanes(m, sources.size(), i -> {
            long offset = 0, size = sizes.get(i);
            for (int stuck = 0; !m.over;) {
                long sent = 0;
                try {
                    HttpURLConnection c = open("PUT", "up/" + m.id + "/" + i + "?offset=" + offset, 30_000);
                    try (InputStream in = source(sources.get(i), offset, names.get(i))) {
                        c.setDoOutput(true);
                        c.setFixedLengthStreamingMode(size - offset);
                        try (OutputStream out = c.getOutputStream()) {
                            byte[] buffer = new byte[BLOCK];
                            while (sent < size - offset && !m.over) {
                                int n = in.read(buffer, 0, (int) Math.min(buffer.length, size - offset - sent));
                                if (n < 0) throw new Broken(names.get(i) + " changed while it was being copied.");
                                out.write(buffer, 0, n);
                                sent += n;
                                m.done.addAndGet(n);
                            }
                        }
                        int status = c.getResponseCode();
                        if (status == 200) { finish(c); return; }
                        if (status == 410 || status == 404) { m.end("Cancelled"); return; }
                        if (status == 507) { m.end("The PC couldn't save it. Its disk may be full."); return; }
                        throw new Refused(status);
                    } finally { if (sent < size - offset) c.disconnect(); }
                } catch (Broken e) { throw e; }
                catch (IOException e) {
                    if (m.over) return;
                    // Find out how much arrived, and carry on from there.
                    pause(Math.min(5000, 500L << Math.min(stuck, 4)));
                    long now;
                    try { now = ((JSONObject) retry("GET", "up/" + m.id + "/" + i, null)).getLong("offset"); }
                    catch (Refused r) { m.end("Cancelled"); return; }
                    m.done.addAndGet((now < 0 ? size : now) - offset - sent);
                    if (now < 0) return;
                    if (now != offset) stuck = 0; else if (++stuck > 6) throw e;
                    offset = now;
                }
            }
        });
        m.end("Sent");
        LinkService.changed();
    }

    /** Trouble with the file itself, where trying again won't help. */
    private static final class Broken extends IOException { Broken(String why) { super(why); } }

    private static InputStream source(Source s, long offset, String name) throws Broken {
        try { return s.open(offset); } catch (IOException | SecurityException e) { throw new Broken("Couldn't read " + name + " on the phone."); }
    }

    // ---- PC to phone ----

    private void receive(Move m) {
        File parts = new File(Files.inbox(), ".partial-" + m.id);
        try {
            if (!Files.allowed(context)) throw new Broken(Files.NO_ACCESS);
            JSONArray list = (JSONArray) retry("GET", "down/" + m.id, null);
            if (!parts.isDirectory() && !parts.mkdirs()) throw new Broken("Couldn't save to the Download folder on the phone.");
            if (parts.getUsableSpace() < m.total) throw new Broken("The phone doesn't have enough free space.");
            Map<String, File> tops = new HashMap<>();
            List<String> saved = new ArrayList<>();
            lanes(m, list.length(), i -> {
                JSONObject f = list.getJSONObject(i);
                File part = new File(parts, i + ".part");
                download(m, i, f.getLong("size"), part);
                if (m.over) return;
                String[] path = f.getString("path").split("/");
                File at = Files.inbox();
                for (int k = 0; k < path.length; k++) {
                    String name = Files.clean(path[k]);
                    if (k == 0 && path.length > 1) synchronized (tops) {
                        // A folder that already exists gets a new name, so nothing in it is touched.
                        File top = tops.get(name);
                        if (top == null) { top = Files.free(new File(at, name), true); top.mkdirs(); tops.put(name, top); }
                        at = top;
                    } else at = new File(at, name);
                }
                File done = Files.save(part, at, f.optLong("changed"));
                synchronized (saved) { saved.add(done.getPath()); }
            });
            if (!m.over) {
                retry("POST", "done/" + m.id, new JSONObject());
                m.end("Saved in Download/Ferry");
            }
            // Makes photos show up in the gallery.
            MediaScannerConnection.scanFile(context, saved.toArray(new String[0]), null, null);
        } catch (IOException | JSONException e) { fail(m, e); }
        finally { Files.dropPartials(parts); LinkService.changed(); }
    }

    private void download(Move m, int i, long size, File part) throws IOException {
        long have = 0;
        for (int stuck = 0; !m.over;) {
            long before = have;
            try {
                HttpURLConnection c = open("GET", "down/" + m.id + "/" + i + "?offset=" + have, 30_000);
                try {
                    int status = c.getResponseCode();
                    if (status == 410 || status == 404) { m.end("Cancelled"); return; }
                    if (status == 409) throw new Broken("A file changed on the PC while it was being sent.");
                    if (status != 200) throw new Refused(status);
                    try (InputStream in = c.getInputStream(); FileOutputStream out = new FileOutputStream(part, have > 0)) {
                        // Encrypted data comes in small pieces, and every write to shared storage is slow, so save up for a big one.
                        byte[] buffer = new byte[(int) Math.max(1, Math.min(1 << 20, size - have))];
                        for (boolean more = true; more && !m.over;) {
                            int full = 0;
                            IOException lost = null;
                            try { for (int n; full < buffer.length && (more = (n = in.read(buffer, full, buffer.length - full)) > 0);) { full += n; m.done.addAndGet(n); } }
                            catch (IOException e) { lost = e; }
                            try { out.write(buffer, 0, full); } catch (IOException e) { throw new Broken("Couldn't save the file on the phone. Its storage may be full."); }
                            have += full;
                            if (lost != null) throw lost;
                        }
                    }
                    if (have == size) return;
                    throw new IOException("short");
                } finally { if (have < size) c.disconnect(); }
            } catch (Broken e) { throw e; }
            catch (IOException e) {
                if (have != before) stuck = 0; else if (++stuck > 12) throw e;
                pause(Math.min(5000, 500L << Math.min(stuck, 4)));
            }
        }
    }

    void cancel(Move m) {
        m.end("Cancelled");
        LinkService.changed();
        work.execute(() -> { try { retry("POST", "fail/" + m.id, new JSONObject()); } catch (IOException | JSONException e) { /* The PC gives up by itself. */ } });
    }

    private void fail(Move m, Exception e) {
        if (stopped) return;
        boolean known = e instanceof Broken || e.getMessage() != null && e.getMessage().endsWith(".");
        String why = known ? e.getMessage() : "The connection to the PC was lost.";
        if (e instanceof Refused) why = "Cancelled";
        m.end(why);
        LinkService.changed();
        try { ask("POST", "fail/" + m.id, new JSONObject().put("error", why), 8000); } catch (IOException | JSONException x) { /* It notices by itself. */ }
    }

    // ---- HTTPS ----

    private HttpURLConnection open(String method, String path, int timeout) throws IOException {
        return open(ssl, pc.host, pc.port, method, pc.token + "/" + path, timeout);
    }

    private static HttpURLConnection open(SSLSocketFactory ssl, String host, int port, String method, String path, int timeout) throws IOException {
        HttpsURLConnection c = (HttpsURLConnection) new URL("https://" + host + ":" + port + "/" + path).openConnection(java.net.Proxy.NO_PROXY);
        c.setSSLSocketFactory(ssl);
        // The fingerprint says who it is. Its address changes.
        c.setHostnameVerifier((h, s) -> true);
        c.setRequestMethod(method);
        c.setConnectTimeout(5000);
        c.setReadTimeout(timeout);
        c.setUseCaches(false);
        c.setRequestProperty("Accept-Encoding", "identity");
        return c;
    }

    private Object ask(String method, String path, Object body, int timeout) throws IOException, JSONException {
        HttpURLConnection c = open(method, path, timeout);
        boolean next = path.startsWith("next");
        if (next) waiting = c;
        try { return talk(c, body); } finally { if (next) waiting = null; }
    }

    private static Object talk(HttpURLConnection c, Object body) throws IOException, JSONException {
        try {
            if (body != null || c.getRequestMethod().equals("POST")) {
                byte[] data = body == null ? new byte[0] : body.toString().getBytes(StandardCharsets.UTF_8);
                c.setDoOutput(true);
                c.setRequestProperty("Content-Type", "application/json");
                c.setFixedLengthStreamingMode(data.length);
                try (OutputStream out = c.getOutputStream()) { out.write(data); }
            }
            int status = c.getResponseCode();
            if (status != 200) throw new Refused(status);
            String text = finish(c);
            return text.isEmpty() ? null : new JSONTokener(text).nextValue();
        } catch (IOException | JSONException e) { c.disconnect(); throw e; }
    }

    private static String finish(HttpURLConnection c) throws IOException {
        try (InputStream in = c.getInputStream()) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[16384];
            for (int n; (n = in.read(buffer)) > 0;) out.write(buffer, 0, n);
            return new String(out.toByteArray(), StandardCharsets.UTF_8);
        }
    }

    /** For small requests: keeps trying for a minute or so while the connection is down. */
    private Object retry(String method, String path, Object body) throws IOException, JSONException {
        for (int n = 0; ; n++) {
            try { return ask(method, path, body, 20_000); }
            catch (Refused e) { throw e; }
            catch (IOException e) { if (n > 15 || stopped) throw e; pause(Math.min(5000, 500L * (n + 1))); }
        }
    }

    /** Swaps the one-use code from the web page for a connection of the app's own. */
    static Store.Pc pair(Uri link, String phoneName, String old) throws IOException, JSONException {
        String key = link.getQueryParameter("k"), host = link.getQueryParameter("a"), code = link.getQueryParameter("c"), port = link.getQueryParameter("p");
        if (key == null || !key.matches("[0-9a-f]{64}") || host == null || !host.matches("[0-9.]{7,15}") || code == null || port == null || !port.matches("[0-9]{1,5}"))
            throw new IOException("That link isn't from Ferry.");
        JSONObject ask = new JSONObject().put("code", code).put("name", phoneName).put("old", old);
        JSONObject reply = (JSONObject) talk(open(pinned(key), host, Integer.parseInt(port), "POST", "pair", 10_000), ask);
        return new Store.Pc(key, host, Integer.parseInt(port), reply.getString("token"), reply.getString("deviceName"));
    }

    /** Accepts only the certificate with this fingerprint. Its owner is the PC whose code was scanned. */
    private static SSLSocketFactory pinned(String key) {
        try {
            SSLContext c = SSLContext.getInstance("TLS");
            c.init(null, new TrustManager[] {new X509TrustManager() {
                @Override public void checkClientTrusted(X509Certificate[] chain, String type) throws CertificateException { throw new CertificateException(); }
                @Override public void checkServerTrusted(X509Certificate[] chain, String type) throws CertificateException {
                    try {
                        StringBuilder hex = new StringBuilder();
                        for (byte b : MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded())) hex.append(String.format("%02x", b));
                        if (!hex.toString().equals(key)) throw new CertificateException("This is a different PC.");
                    } catch (java.security.NoSuchAlgorithmException e) { throw new CertificateException(e); }
                }
                @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            }}, null);
            return c.getSocketFactory();
        } catch (java.security.GeneralSecurityException e) { throw new IllegalStateException(e); }
    }
}
