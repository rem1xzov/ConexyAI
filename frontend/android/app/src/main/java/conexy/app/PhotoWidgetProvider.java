package conexy.app;

import android.app.PendingIntent;
import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProvider;
import android.appwidget.AppWidgetProviderInfo;
import android.content.ComponentName;
import android.net.Uri;
import android.os.Bundle;
import java.util.UUID;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.os.Build;
import android.view.View;
import android.widget.RemoteViews;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;

/** Keeps the existing component name and already placed photo widgets on upgrades.
 * Newly created widgets contain only a bounded text note and an app-owned style. */
public class PhotoWidgetProvider extends AppWidgetProvider {
    private static final String PREFS = "conexy_photo_widget";
    private static final String ACTION_PINNED = "conexy.app.WIDGET_PINNED_PRIVATE";
    private static final String EXTRA_NOTE = "note";
    private static final int RENDER_MAX_SIDE = 720;

    private static SharedPreferences prefs(Context context) {
        return context.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    static boolean canPin(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return false;
        try { return AppWidgetManager.getInstance(context).isRequestPinAppWidgetSupported(); }
        catch (RuntimeException unavailable) { return false; }
    }

    static boolean requestPin(Context context, WidgetNote note) {
        if (!canPin(context)) return false;
        // A per-request explicit one-shot callback, not a global pending note. A cancelled launcher
        // dialog cannot leak its draft into the next widget. The system fills in the new widget ID.
        Intent result = new Intent(context, PhotoWidgetProvider.class).setAction(ACTION_PINNED)
                .setData(Uri.fromParts("conexy-widget", UUID.randomUUID().toString(), null))
                .putExtra(EXTRA_NOTE, note.serialize());
        int flags = PendingIntent.FLAG_ONE_SHOT;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) flags |= PendingIntent.FLAG_MUTABLE;
        PendingIntent callback = PendingIntent.getBroadcast(context, 0, result, flags);
        try {
            AppWidgetManager manager = AppWidgetManager.getInstance(context);
            Bundle options = new Bundle();
            options.putParcelable(AppWidgetManager.EXTRA_APPWIDGET_PREVIEW, note.views(context));
            boolean accepted = manager.requestPinAppWidget(new ComponentName(context, PhotoWidgetProvider.class), options, callback);
            if (!accepted) callback.cancel();
            return accepted;
        } catch (RuntimeException denied) { callback.cancel(); return false; }
    }

    @Override
    public void onReceive(Context context, Intent intent) {
        if (!ACTION_PINNED.equals(intent.getAction())) { super.onReceive(context, intent); return; }
        AppWidgetManager manager = AppWidgetManager.getInstance(context);
        int id = intent.getIntExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, AppWidgetManager.INVALID_APPWIDGET_ID);
        if (id == AppWidgetManager.INVALID_APPWIDGET_ID) return;
        AppWidgetProviderInfo info = manager.getAppWidgetInfo(id);
        if (info == null || !new ComponentName(context, PhotoWidgetProvider.class).equals(info.provider)) return;
        SharedPreferences store = prefs(context);
        if (store.contains("text_" + id) || store.contains("cfg_" + id)) return;
        try {
            WidgetNote note = WidgetNote.parse(intent.getStringExtra(EXTRA_NOTE));
            store.edit().putString("text_" + id, note.serialize()).apply();
            render(context, manager, id);
        } catch (Exception invalid) { /* Not a valid locally generated note. */ }
    }

    // Only the app-private JPEG files that earlier releases created, never an agent-supplied path.
    private static File legacyFile(Context context, String path) {
        if (path == null) return null;
        try {
            File dir = new File(context.getFilesDir(), "widgets").getCanonicalFile();
            File file = new File(path).getCanonicalFile();
            if (dir.equals(file.getParentFile()) && file.getName().matches("widget_[0-9]+\\.jpg") && file.isFile()) return file;
        } catch (java.io.IOException ignored) {}
        return null;
    }

    @Override
    public void onUpdate(Context context, AppWidgetManager manager, int[] appWidgetIds) {
        for (int id : appWidgetIds) {
            render(context, manager, id);
        }
    }

    @Override
    public void onDeleted(Context context, int[] appWidgetIds) {
        SharedPreferences prefs = prefs(context);
        SharedPreferences.Editor editor = prefs.edit();
        for (int id : appWidgetIds) {
            String raw = prefs.getString("cfg_" + id, null);
            if (raw != null) {
                try {
                    //noinspection ResultOfMethodCallIgnored
                    File photo = legacyFile(context, new JSONObject(raw).optString("path"));
                    if (photo != null) photo.delete();
                } catch (JSONException ignored) {
                    // файл не определить — пропускаем
                }
            }
            editor.remove("cfg_" + id).remove("text_" + id);
        }
        editor.apply();
    }

    private static void render(Context context, AppWidgetManager manager, int id) {
        SharedPreferences prefs = prefs(context);
        String raw = prefs.getString("cfg_" + id, null);
        JSONObject cfg = null;
        try {
            if (raw != null) {
                cfg = new JSONObject(raw);
            }
        } catch (JSONException ignored) {
            cfg = null;
        }

        if (cfg == null) {
            WidgetNote note = null;
            try { note = WidgetNote.parse(prefs.getString("text_" + id, null)); } catch (Exception ignored) {}
            if (note == null) note = new WidgetNote(context.getString(R.string.widget_note_label),
                    context.getString(R.string.widget_note_empty), "paper");
            RemoteViews view = note.views(context);
            view.setOnClickPendingIntent(R.id.note_root, openApp(context));
            manager.updateAppWidget(id, view);
            return;
        }
        RemoteViews views = new RemoteViews(context.getPackageName(), R.layout.widget_photo);
        Bitmap bitmap = null;
        String caption = "";
        if (cfg != null) {
            caption = cfg.optString("caption", "");
            File file = legacyFile(context, cfg.optString("path"));
            bitmap = file == null ? null : loadScaled(file.getPath());
        }
        if (bitmap != null) {
            views.setImageViewBitmap(R.id.widget_image, bitmap);
            views.setViewVisibility(R.id.widget_empty, View.GONE);
        } else {
            views.setImageViewBitmap(R.id.widget_image, null);
            views.setViewVisibility(R.id.widget_empty, View.VISIBLE);
        }
        if (caption.isEmpty()) {
            views.setViewVisibility(R.id.widget_caption, View.GONE);
        } else {
            views.setViewVisibility(R.id.widget_caption, View.VISIBLE);
            views.setTextViewText(R.id.widget_caption, caption);
        }

        views.setOnClickPendingIntent(R.id.widget_root, openApp(context));
        manager.updateAppWidget(id, views);
    }

    private static PendingIntent openApp(Context context) {
        Intent open = new Intent(context, MainActivity.class);
        open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        return PendingIntent.getActivity(context, 0, open, PendingIntent.FLAG_IMMUTABLE);
    }

    private static Bitmap loadScaled(String path) {
        if (path == null || path.isEmpty() || !new File(path).isFile()) {
            return null;
        }
        BitmapFactory.Options bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        BitmapFactory.decodeFile(path, bounds);
        int sample = 1;
        int longest = Math.max(bounds.outWidth, bounds.outHeight);
        while (longest > 0 && longest / (sample * 2) >= RENDER_MAX_SIDE) {
            sample *= 2;
        }
        BitmapFactory.Options options = new BitmapFactory.Options();
        options.inSampleSize = sample;
        return BitmapFactory.decodeFile(path, options);
    }
}
