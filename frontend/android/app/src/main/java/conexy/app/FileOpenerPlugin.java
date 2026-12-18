package conexy.app;

import android.Manifest;
import android.content.ActivityNotFoundException;
import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Intent;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.os.Handler;
import android.os.Looper;
import android.provider.MediaStore;
import android.util.Base64;
import android.widget.Toast;

import androidx.annotation.RequiresApi;
import androidx.core.content.FileProvider;

import com.getcapacitor.JSObject;
import com.getcapacitor.PermissionState;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.getcapacitor.annotation.Permission;
import com.getcapacitor.annotation.PermissionCallback;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.OutputStream;

/**
 * ATTACHMENT_ORIGINALS: открывает файл, который пользователь сам отправил в чат, в системном
 * приложении (просмотрщик PDF, офис, галерея). В WebView скачивание blob-ссылок не работает,
 * поэтому байты приходят из страницы, кладутся в cache/share/attachments/ (эта папка уже отдаётся
 * через FileProvider) и открываются через ACTION_VIEW.
 *
 * <p>DOWNLOAD_NATIVE: {@link #save(PluginCall)} — та же доставка байтов, но с сохранением в общую
 * папку «Загрузки», чтобы кнопка «Скачать» в артефактах, файлах и вложениях работала в приложении.
 * На Android 10+ пишем через MediaStore (разрешение не нужно), на более старых — напрямую в
 * Downloads с WRITE_EXTERNAL_STORAGE (в манифесте он объявлен с maxSdkVersion=28).
 */
@CapacitorPlugin(
        name = "FileOpener",
        permissions = {
            @Permission(alias = "storage", strings = { Manifest.permission.WRITE_EXTERNAL_STORAGE })
        })
public class FileOpenerPlugin extends Plugin {

    /** Предел на один файл — как у вложений сайта (40 МБ сырых байт). */
    private static final long MAX_BYTES = 40_000_000L;
    private static final long MAX_CACHE_BYTES = 240_000_000L;
    private static final Object ATTACHMENT_CACHE_LOCK = new Object();

    private static void pruneAttachments(File root) {
        File[] entries = root.listFiles();
        if (entries == null) return;
        long cutoff = System.currentTimeMillis() - 24L * 60 * 60 * 1000;
        for (File entry : entries) {
            if (entry.lastModified() >= cutoff) continue;
            File[] files = entry.listFiles();
            if (files != null) {
                for (File file : files) file.delete();
            }
            entry.delete();
        }
    }

    private static long attachmentCacheBytes(File root) throws IOException {
        File[] entries = root.listFiles();
        if (entries == null) throw new IOException("Cannot inspect the attachment cache");
        long bytes = 0;
        for (File entry : entries) {
            if (entry.isFile()) {
                bytes += entry.length();
                continue;
            }
            File[] files = entry.listFiles();
            if (files == null) throw new IOException("Cannot inspect a cached attachment");
            for (File file : files) bytes += file.length();
        }
        return bytes;
    }

    @PluginMethod
    public void open(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        String base64 = call.getString("base64");
        String fileName = safeName(call.getString("fileName"));
        String contentType = call.getString("contentType");
        if (base64 == null || base64.isEmpty()) {
            call.reject("No file data", "NO_DATA");
            return;
        }
        if (base64.length() > ((MAX_BYTES + 2) / 3) * 4) {
            call.reject("File is too large", "TOO_LARGE");
            return;
        }
        if (contentType == null || contentType.isEmpty() || !contentType.contains("/")) {
            contentType = "application/octet-stream";
        }

        File file;
        try {
            byte[] bytes = Base64.decode(base64, Base64.DEFAULT);
            if (bytes.length > MAX_BYTES) {
                call.reject("File is too large", "TOO_LARGE");
                return;
            }
            File dir = new File(new File(getContext().getCacheDir(), "share"), "attachments");
            if (!dir.isDirectory() && !dir.mkdirs()) {
                call.reject("Cannot create the cache folder", "IO");
                return;
            }
            synchronized (ATTACHMENT_CACHE_LOCK) {
                pruneAttachments(dir);
                if (attachmentCacheBytes(dir) > MAX_CACHE_BYTES - bytes.length) {
                    // Keep attachments already handed to a viewer accessible until they expire.
                    call.reject("Attachment cache is full. Use Download or clear the app cache.", "CACHE_FULL");
                    return;
                }
                // The grant is for a URI path, not immutable file bytes. Never reuse that path.
                File slot = new File(dir, java.util.UUID.randomUUID().toString());
                if (!slot.mkdir()) throw new IOException("Cannot prepare the cache file");
                file = new File(slot, fileName);
                try (FileOutputStream out = new FileOutputStream(file)) {
                    out.write(bytes);
                } catch (IOException e) {
                    file.delete();
                    slot.delete();
                    throw e;
                }
            }
        } catch (IllegalArgumentException | IOException e) {
            call.reject("Cannot write the file", "IO");
            return;
        }

        Uri uri = FileProvider.getUriForFile(getContext(), getContext().getPackageName() + ".fileprovider", file);
        Intent view = new Intent(Intent.ACTION_VIEW);
        view.setDataAndType(uri, contentType);
        view.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        Intent chooser = Intent.createChooser(view, fileName);
        chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_GRANT_READ_URI_PERMISSION);
        try {
            getActivity().startActivity(chooser);
        } catch (ActivityNotFoundException e) {
            call.reject("No app can open this file", "NO_APP");
            return;
        }
        JSObject result = new JSObject();
        result.put("opened", true);
        call.resolve(result);
    }

    /**
     * DOWNLOAD_NATIVE: сохраняет файл в общую папку «Загрузки» и показывает Toast.
     * Результат: {@code { saved: true, fileName, uri | path }}. Вызывается из JS только со страницы
     * нашего сервера (OriginGuard) и с теми же ограничениями, что и open().
     */
    @PluginMethod
    public void save(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        // Android 10+: MediaStore.Downloads пишет в «Загрузки» без разрешений.
        // Android 6–9: для общей папки нужен WRITE_EXTERNAL_STORAGE — спрашиваем его один раз.
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q && getPermissionState("storage") != PermissionState.GRANTED) {
            requestPermissionForAlias("storage", call, "storagePermission");
            return;
        }
        saveNow(call);
    }

    @PermissionCallback
    private void storagePermission(PluginCall call) {
        if (getPermissionState("storage") != PermissionState.GRANTED) {
            // Без разрешения в общую «Загрузки» не записать; JS откатится на open() — файл
            // откроется в системном приложении, откуда его тоже можно сохранить.
            call.reject("Storage permission denied", "PERMISSION_DENIED");
            return;
        }
        saveNow(call);
    }

    private void saveNow(PluginCall call) {
        String base64 = call.getString("base64");
        String fileName = safeName(call.getString("fileName"));
        String contentType = normalizeMime(call.getString("contentType"));
        if (base64 == null || base64.isEmpty()) {
            call.reject("No file data", "NO_DATA");
            return;
        }
        if (base64.length() > ((MAX_BYTES + 2) / 3) * 4) {
            call.reject("File is too large", "TOO_LARGE");
            return;
        }

        byte[] bytes;
        try {
            bytes = Base64.decode(base64, Base64.DEFAULT);
        } catch (IllegalArgumentException e) {
            call.reject("Cannot decode the file", "IO");
            return;
        }
        if (bytes.length > MAX_BYTES) {
            call.reject("File is too large", "TOO_LARGE");
            return;
        }

        JSObject result;
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                result = saveToMediaStore(fileName, contentType, bytes);
            } else {
                result = saveToLegacyDownloads(fileName, bytes);
            }
        } catch (IOException | RuntimeException e) {
            // RuntimeException — на случай неожиданного отказа ContentResolver/FileProvider:
            // JS-промис всё равно должен завершиться, а не висеть.
            call.reject("Cannot save the file", "IO");
            return;
        }

        String savedName = result.getString("fileName", fileName);
        notifySaved(savedName);
        call.resolve(result);
    }

    /** Android 10+: вставка в MediaStore.Downloads (IS_PENDING скрывает файл до конца записи). */
    @RequiresApi(Build.VERSION_CODES.Q)
    private JSObject saveToMediaStore(String fileName, String contentType, byte[] bytes) throws IOException {
        ContentResolver resolver = getContext().getContentResolver();
        ContentValues values = new ContentValues();
        values.put(MediaStore.MediaColumns.DISPLAY_NAME, fileName);
        values.put(MediaStore.MediaColumns.MIME_TYPE, contentType);
        values.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS);
        values.put(MediaStore.MediaColumns.IS_PENDING, 1);

        Uri uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
        if (uri == null) {
            throw new IOException("MediaStore insert failed");
        }
        try (OutputStream out = resolver.openOutputStream(uri)) {
            if (out == null) {
                throw new IOException("MediaStore openOutputStream failed");
            }
            out.write(bytes);
        } catch (IOException | RuntimeException error) {
            // Не оставляем недописанную запись в «Загрузках».
            try {
                resolver.delete(uri, null, null);
            } catch (RuntimeException ignored) {
                // запись уже недоступна
            }
            if (error instanceof IOException) {
                throw (IOException) error;
            }
            throw new IOException("Cannot write the file", error);
        }

        try {
            ContentValues done = new ContentValues();
            done.put(MediaStore.MediaColumns.IS_PENDING, 0);
            resolver.update(uri, done, null, null);
        } catch (RuntimeException error) {
            // Файл остался бы скрытым (IS_PENDING=1) — убираем запись и отдаём ошибку.
            try {
                resolver.delete(uri, null, null);
            } catch (RuntimeException ignored) {
                // запись уже недоступна
            }
            throw new IOException("Cannot finalize the file", error);
        }

        String savedName = fileName;
        try (Cursor cursor = resolver.query(
                uri, new String[] { MediaStore.MediaColumns.DISPLAY_NAME }, null, null, null)) {
            if (cursor != null && cursor.moveToFirst()) {
                String actual = cursor.getString(0);
                if (actual != null && !actual.isEmpty()) {
                    savedName = actual;
                }
            }
        } catch (RuntimeException ignored) {
            // Имя не критично: файл уже сохранён, отдаём запрошенное.
        }

        JSObject result = new JSObject();
        result.put("saved", true);
        result.put("fileName", savedName);
        result.put("uri", uri.toString());
        return result;
    }

    /** Android 6–9: прямая запись в общедоступную папку Download (нужен WRITE_EXTERNAL_STORAGE). */
    @SuppressWarnings("deprecation")
    private JSObject saveToLegacyDownloads(String fileName, byte[] bytes) throws IOException {
        File dir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS);
        if (dir == null) {
            throw new IOException("Downloads folder is unavailable");
        }
        if (!dir.isDirectory() && !dir.mkdirs()) {
            throw new IOException("Cannot create the Downloads folder");
        }
        File target = uniqueFile(dir, fileName);
        try (FileOutputStream out = new FileOutputStream(target)) {
            out.write(bytes);
        }
        JSObject result = new JSObject();
        result.put("saved", true);
        result.put("fileName", target.getName());
        result.put("path", target.getAbsolutePath());
        return result;
    }

    /** Свободное имя в папке: «файл.pdf» → «файл (1).pdf», чтобы не перезаписать чужой файл. */
    private static File uniqueFile(File dir, String fileName) {
        File candidate = new File(dir, fileName);
        if (!candidate.exists()) {
            return candidate;
        }
        int dot = fileName.lastIndexOf('.');
        String stem = dot > 0 ? fileName.substring(0, dot) : fileName;
        String ext = dot > 0 ? fileName.substring(dot) : "";
        for (int i = 1; i < 1000; i++) {
            File next = new File(dir, stem + " (" + i + ")" + ext);
            if (!next.exists()) {
                return next;
            }
        }
        return new File(dir, stem + " (" + System.currentTimeMillis() + ")" + ext);
    }

    /** MIME для MediaStore — без параметров вроде «;charset=utf-8» и с проверкой формата. */
    private static String normalizeMime(String raw) {
        String type = raw == null ? "" : raw.trim();
        int semicolon = type.indexOf(';');
        if (semicolon >= 0) {
            type = type.substring(0, semicolon).trim();
        }
        return type.isEmpty() || !type.contains("/") ? "application/octet-stream" : type;
    }

    /** Toast показываем из главного потока: плагин вызывается на фоновом потоке Capacitor. */
    private void notifySaved(String fileName) {
        String message = "Сохранено в «Загрузки»: " + fileName;
        new Handler(Looper.getMainLooper()).post(() ->
                Toast.makeText(getContext().getApplicationContext(), message, Toast.LENGTH_SHORT).show());
    }

    /** Только имя файла, без путей и управляющих символов. */
    private static String safeName(String raw) {
        String name = raw == null ? "" : raw;
        int slash = Math.max(name.lastIndexOf('/'), name.lastIndexOf('\\'));
        if (slash >= 0) {
            name = name.substring(slash + 1);
        }
        name = name.replaceAll("[\\p{Cntrl}:*?\"<>|]", "_").trim();
        if (name.isEmpty() || name.equals(".") || name.equals("..")) {
            name = "file";
        }
        return name.length() > 120 ? name.substring(name.length() - 120) : name;
    }
}
