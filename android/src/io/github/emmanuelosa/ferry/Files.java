package io.github.emmanuelosa.ferry;

import android.Manifest;
import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Environment;
import java.io.File;
import java.io.IOException;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Everything Ferry does with the phone's storage: list, read and add. There is no code here that deletes or replaces a person's files. */
final class Files {
    static final String NO_ACCESS = "File access is off. Open the Ferry app on the phone and tap Allow.";

    static boolean allowed(Context c) {
        if (Build.VERSION.SDK_INT >= 30) return Environment.isExternalStorageManager();
        return c.checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE) == PackageManager.PERMISSION_GRANTED;
    }

    /** The phone's own storage, then any memory cards. */
    static List<File> roots(Context c) {
        Set<File> found = new LinkedHashSet<>();
        found.add(Environment.getExternalStorageDirectory());
        for (File f : c.getExternalFilesDirs(null)) {
            if (f == null) continue;
            int cut = f.getPath().indexOf("/Android/");
            if (cut > 0) found.add(new File(f.getPath().substring(0, cut)));
        }
        return new ArrayList<>(found);
    }

    /** Only storage that a person can see in a file manager, never other parts of the system. */
    static File check(Context c, String path) throws IOException {
        File file = new File(path).getCanonicalFile();
        for (File root : roots(c)) {
            String r = root.getCanonicalPath();
            if (file.getPath().equals(r) || file.getPath().startsWith(r + "/")) return file;
        }
        throw new IOException("That folder isn't part of the phone's storage.");
    }

    private static JSONObject entry(File f, String name) throws JSONException {
        boolean folder = f.isDirectory();
        return new JSONObject().put("name", name).put("path", f.getPath()).put("folder", folder).put("size", folder ? 0 : f.length()).put("changed", f.lastModified());
    }

    static JSONArray list(Context c, String path) throws IOException, JSONException {
        if (!allowed(c)) throw new IOException(NO_ACCESS);
        JSONArray out = new JSONArray();
        List<File> roots = roots(c);
        if (path.isEmpty() && roots.size() > 1) {
            for (int i = 0; i < roots.size(); i++) out.put(entry(roots.get(i), i == 0 ? "Phone storage" : roots.size() == 2 ? "Memory card" : "Memory card " + i));
            return out;
        }
        File[] all = (path.isEmpty() ? roots.get(0) : check(c, path)).listFiles();
        if (all == null) throw new IOException("Android doesn't let apps open this folder.");
        for (File f : all) if (!f.getName().startsWith(".")) out.put(entry(f, f.getName()));
        return out;
    }

    /** Every file in the chosen files and folders. */
    static JSONArray find(Context c, JSONArray chosen) throws IOException, JSONException {
        if (!allowed(c)) throw new IOException(NO_ACCESS);
        JSONArray out = new JSONArray();
        Set<String> used = new HashSet<>();
        for (int i = 0; i < chosen.length(); i++) {
            File f = check(c, chosen.getString(i));
            if (!f.exists()) throw new IOException(f.getName() + " is no longer on the phone.");
            String name = f.getName();
            for (int n = 2; !used.add(name.toLowerCase(Locale.ROOT)); n++) name = numbered(f.getName(), n, f.isDirectory());
            walk(f, name, out);
        }
        return out;
    }

    private static void walk(File f, String relative, JSONArray out) throws JSONException {
        if (out.length() > 200_000) return;
        if (!f.isDirectory()) {
            out.put(new JSONObject().put("path", f.getPath()).put("relative", relative).put("size", f.length()).put("changed", f.lastModified()));
            return;
        }
        File[] all = f.listFiles();
        if (all != null) for (File inside : all) walk(inside, relative + "/" + inside.getName(), out);
    }

    static String numbered(String name, int n, boolean folder) {
        int dot = folder ? -1 : name.lastIndexOf('.');
        return dot <= 0 ? name + " (" + n + ")" : name.substring(0, dot) + " (" + n + ")" + name.substring(dot);
    }

    /** Files from the PC go here. */
    static File inbox() { return new File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "Ferry"); }

    /** A name this phone can store, which can't climb out of its folder. */
    static String clean(String part) {
        String s = part.replaceAll("[\\\\/:*?\"<>|\\p{Cntrl}]", "_").trim();
        return s.isEmpty() || s.equals(".") || s.equals("..") ? "_" : s;
    }

    static File free(File wanted, boolean folder) {
        File f = wanted;
        for (int n = 2; f.exists(); n++) f = new File(wanted.getParentFile(), numbered(wanted.getName(), n, folder));
        return f;
    }

    private static final Object SAVING = new Object();

    /** Moves a finished file into place under a free name. */
    static File save(File partial, File wanted, long changed) throws IOException {
        File folder = wanted.getParentFile();
        if (!folder.isDirectory() && !folder.mkdirs() && !folder.isDirectory()) throw new IOException("Couldn't make the folder " + folder.getName() + ".");
        synchronized (SAVING) {
            File target = free(wanted, false);
            if (!partial.renameTo(target)) throw new IOException("Couldn't save " + wanted.getName() + ".");
            if (changed > 0) target.setLastModified(changed);
            return target;
        }
    }

    /** Clears Ferry's own unfinished downloads, and nothing else. */
    static void dropPartials(File folder) {
        File[] all = folder.listFiles();
        if (all != null) for (File f : all) if (f.isFile() && f.getName().endsWith(".part")) f.delete();
        folder.delete();
    }
}
