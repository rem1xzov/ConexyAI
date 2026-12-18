package conexy.app;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.util.Log;
import android.view.WindowManager;

import androidx.core.app.NotificationManagerCompat;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.PermissionState;
import com.getcapacitor.annotation.CapacitorPlugin;
import com.getcapacitor.annotation.Permission;
import com.getcapacitor.annotation.PermissionCallback;
import com.google.firebase.FirebaseApp;
import com.google.firebase.messaging.FirebaseMessaging;
import org.json.JSONObject;

import java.lang.ref.WeakReference;
import java.util.ArrayList;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

/** Store build: a plain-text widget is the only agent operation. Push and PC approvals are independent. */
@CapacitorPlugin(name = "PhoneAgent", permissions = {
        @Permission(alias = "notifications", strings = { Manifest.permission.POST_NOTIFICATIONS })
})
public class PhoneAgentPlugin extends Plugin {
    private static final String TAG = "PhoneAgent";
    private static final String PREFS = "conexy_phone_agent";
    private static final String KEY_PUSH_TOKEN = "push_token";
    /**
     * NATIVE_AGENT_SWITCH: выключатель «Агент телефона» хранится нативно — проверка только в JS обходилась
     * прямым вызовом execute. Ключа нет (старый веб-клиент ещё не вызывал setEnabled) — считаем
     * включённым, как и дефолт в JS; новый клиент синхронизирует флаг при старте.
     */
    private static final String KEY_AGENT_ENABLED = "agent_enabled";

    private static volatile WeakReference<PhoneAgentPlugin> live;

    private static final class Pending {
        final ScheduledFuture<?> timeout;
        final Runnable fallback;

        Pending(ScheduledFuture<?> timeout, Runnable fallback) {
            this.timeout = timeout;
            this.fallback = fallback;
        }
    }

    private final ExecutorService executor = Executors.newCachedThreadPool();
    private final ScheduledExecutorService timer = Executors.newSingleThreadScheduledExecutor(r -> {
        Thread thread = new Thread(r, "conexy-phone-timeout");
        thread.setDaemon(true);
        return thread;
    });
    private final Map<PluginCall, Pending> pending = new ConcurrentHashMap<>();
    // Access these fields on the UI thread only.
    private AlertDialog preview;
    private String previewCallId;
    private String authSessionToken;
    private JSObject launchNotification;
    private String lastPermissions;

    // ---------------------------------------------------------------- жизненный цикл

    @Override
    public void load() {
        live = new WeakReference<>(this);
        NotificationHelper.ensureChannels(getContext());

        Activity activity = getActivity();
        if (activity != null) {
            JSObject data = notificationData(activity.getIntent());
            if (data != null) {
                launchNotification = data;
                notifyListeners("notificationOpened", data, true);
            }
        }

    }

    @Override
    protected void handleOnNewIntent(Intent intent) {
        JSObject data = notificationData(intent);
        if (data != null) {
            notifyListeners("notificationOpened", data, true);
        }
    }

    @Override
    protected void handleOnResume() {
        String current = notificationState();
        if (lastPermissions != null && !current.equals(lastPermissions)) {
            notifyListeners("permissionsChanged", permissionsPayload());
        }
        lastPermissions = current;
    }

    @Override
    protected void handleOnPause() {
        dismissPreview();
        super.handleOnPause();
    }

    private void dismissPreview() {
        if (preview != null) preview.dismiss();
    }

    @Override
    protected void handleOnDestroy() {
        WeakReference<PhoneAgentPlugin> ref = live;
        if (ref != null && ref.get() == this) {
            live = null;
        }
        dismissPreview();
        // Activity учиттожена: все незавершённые вызовы закрываем ошибкой, а не оставляем висеть.
        for (Pending item : new ArrayList<>(pending.values())) {
            try {
                item.fallback.run();
            } catch (Throwable ignored) {
                // вызов уже не доставить
            }
        }
        pending.clear();
        timer.shutdownNow();
        executor.shutdown();
        super.handleOnDestroy();
    }

    // ---------------------------------------------------------------- гарантия ответа

    /** Если вызов не завершился за {@code ms}, выполняется {@code fallback} (он обязан вызвать settle). */
    private void arm(final PluginCall call, long ms, final Runnable fallback) {
        try {
            ScheduledFuture<?> future = timer.schedule(() -> {
                try {
                    fallback.run();
                } catch (Throwable error) {
                    Log.w(TAG, "Тайм-аут вызова: " + error.getClass().getSimpleName());
                }
            }, ms, TimeUnit.MILLISECONDS);
            pending.put(call, new Pending(future, fallback));
        } catch (RejectedExecutionException error) {
            fallback.run();
        }
    }

    /** Единственный путь ответа в JS: повторный вызов после завершения/тайм-аута игнорируется. */
    private void settle(PluginCall call, JSObject ret) {
        Pending item = pending.remove(call);
        if (item != null) {
            item.timeout.cancel(false);
        }
        synchronized (call) {
            if (call.isReleased()) {
                return;
            }
            try {
                call.resolve(ret);
            } catch (Throwable error) {
                Log.w(TAG, "Не удалось ответить в JS: " + error.getClass().getSimpleName());
            }
        }
    }

    /** Из {@link PhoneFirebaseService}: токен FCM обновился. */
    static void dispatchPushToken(String token) {
        if (token == null || token.isEmpty()) {
            return;
        }
        WeakReference<PhoneAgentPlugin> ref = live;
        PhoneAgentPlugin plugin = ref == null ? null : ref.get();
        if (plugin != null) {
            plugin.getContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                    .edit().putString(KEY_PUSH_TOKEN, token).apply();
            plugin.notifyListeners("pushToken", new JSObject().put("token", token));
        }
    }

    private String notificationState() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            PermissionState permission = getPermissionState("notifications");
            if (permission != PermissionState.GRANTED) {
                return permission == PermissionState.DENIED ? "denied" : "prompt";
            }
        }
        return NotificationManagerCompat.from(getContext()).areNotificationsEnabled() ? "granted" : "denied";
    }

    private JSObject permissionsPayload() {
        return new JSObject().put("permissions", new JSObject().put("notifications", notificationState()));
    }

    private JSObject notificationData(Intent intent) {
        if (intent == null || !intent.getBooleanExtra(NotificationHelper.EXTRA_FROM_NOTIFICATION, false)) {
            return null;
        }
        intent.removeExtra(NotificationHelper.EXTRA_FROM_NOTIFICATION);
        JSObject data = new JSObject();
        putIfPresent(data, "type", intent.getStringExtra(NotificationHelper.EXTRA_TYPE));
        putIfPresent(data, "taskId", intent.getStringExtra(NotificationHelper.EXTRA_TASK_ID));
        putIfPresent(data, "chatId", intent.getStringExtra(NotificationHelper.EXTRA_CHAT_ID));
        putIfPresent(data, "actionId", intent.getStringExtra(NotificationHelper.EXTRA_ACTION_ID));
        data.put("dangerous", intent.getBooleanExtra(NotificationHelper.EXTRA_DANGEROUS, false));
        return data;
    }

    private static void putIfPresent(JSObject target, String key, String value) {
        if (value != null && !value.isEmpty()) {
            target.put(key, value);
        }
    }

    // Agent input is data, never a command, URL, path, HTML, JS, or Android Intent.
    @PluginMethod
    public void execute(PluginCall call) {
        if (!OriginGuard.check(this, call)) return;
        if (!"phone_widget_preview".equals(call.getString("tool"))) {
            widgetResult(call, "UNSUPPORTED_PHONE_TOOL", true);
            return;
        }
        if (!isAgentEnabled()) { widgetResult(call, "WIDGET_DISABLED", true); return; }
        Object raw = call.getData().opt("args");
        final WidgetNote note;
        try {
            if (!(raw instanceof String) && !(raw instanceof JSONObject)) throw new IllegalArgumentException();
            note = WidgetNote.parse(raw.toString());
        } catch (Exception error) {
            widgetResult(call, "WIDGET_INVALID", true);
            return;
        }
        if (getActivity() == null) { widgetResult(call, "WIDGET_FOREGROUND_REQUIRED", true); return; }
        getActivity().runOnUiThread(() -> showPreview(call, note));
    }

    private static void widgetResult(PluginCall call, String code, boolean error) {
        call.resolve(new JSObject().put("output", code).put("isError", error));
    }

    private void showPreview(PluginCall call, WidgetNote note) {
        Activity activity = getActivity();
        if (preview != null) { widgetResult(call, "WIDGET_BUSY", true); return; }
        if (activity == null || activity.isFinishing() || activity.isDestroyed() || !activity.hasWindowFocus()) {
            widgetResult(call, "WIDGET_FOREGROUND_REQUIRED", true);
            return;
        }
        if (!OriginGuard.isTrustedUrl(OriginGuard.currentUrl(getBridge())) || !isAgentEnabled()) {
            widgetResult(call, "WIDGET_DISABLED", true);
            return;
        }
        if (!PhotoWidgetProvider.canPin(activity)) { widgetResult(call, "WIDGET_UNSUPPORTED", true); return; }

        // Reuse the native RemoteViews for the preview; it has no interactive fields.
        android.view.View sample = note.views(activity).apply(activity, null);
        ((android.widget.TextView)sample.findViewById(R.id.note_title)).setMaxLines(Integer.MAX_VALUE);
        ((android.widget.TextView)sample.findViewById(R.id.note_body)).setMaxLines(Integer.MAX_VALUE);
        android.widget.ScrollView scroll = new android.widget.ScrollView(activity);
        scroll.addView(sample);
        boolean[] answered = { false };
        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle("Добавить виджет Conexy?")
                .setMessage("Этот текст будет виден на главном экране. Не размещайте пароли и личные данные.")
                .setView(scroll)
                .setPositiveButton("К размещению", (d, which) -> {
                    answered[0] = true;
                    if (activity.isFinishing() || activity.isDestroyed() || !isAgentEnabled()
                            || !OriginGuard.isTrustedUrl(OriginGuard.currentUrl(getBridge()))) {
                        widgetResult(call, "WIDGET_CANCELLED", false);
                        return;
                    }
                    boolean requested = PhotoWidgetProvider.requestPin(activity, note);
                    // Android only acknowledges dispatch; the launcher owns final confirmation.
                    widgetResult(call, requested ? "WIDGET_PIN_REQUESTED" : "WIDGET_UNSUPPORTED", !requested);
                })
                .setNegativeButton("Отмена", null)
                .create();
        dialog.setOnDismissListener(d -> {
            if (preview == dialog) { preview = null; previewCallId = null; }
            if (!answered[0]) widgetResult(call, "WIDGET_CANCELLED", false);
        });
        preview = dialog;
        previewCallId = call.getString("callId");
        try {
            dialog.show();
            // The confirmation is a decision, not a decoration; reject touches obscured by overlays.
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setFilterTouchesWhenObscured(true);
        } catch (WindowManager.BadTokenException | IllegalStateException error) {
            preview = null;
            previewCallId = null;
            if (!answered[0]) { answered[0] = true; widgetResult(call, "WIDGET_FOREGROUND_REQUIRED", true); }
        }
    }

    @PluginMethod
    public void cancelTool(PluginCall call) {
        if (!OriginGuard.check(this, call)) return;
        String id = call.getString("callId");
        getActivity().runOnUiThread(() -> {
            boolean matches = id != null && id.equals(previewCallId) && preview != null;
            if (matches) dismissPreview();
            call.resolve(new JSObject().put("accepted", matches));
        });
    }

    private void safeBackground(Runnable task) {
        try {
            executor.execute(task);
        } catch (RejectedExecutionException ignored) {
            // плагин уже закрыт
        }
    }

    // ---------------------------------------------------------------- JS-методы

    private boolean isAgentEnabled() {
        return getContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE).getBoolean(KEY_AGENT_ENABLED, true);
    }

    @PluginMethod
    public void setEnabled(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        Boolean value = call.getBoolean("enabled");
        if (value == null) {
            call.reject("Не передан enabled", "ENABLED_REQUIRED");
            return;
        }
        getContext().getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .edit().putBoolean(KEY_AGENT_ENABLED, value).apply();
        if (!value && getActivity() != null) getActivity().runOnUiThread(this::dismissPreview);
        call.resolve(new JSObject().put("enabled", value.booleanValue()));
    }

    @PluginMethod
    public void info(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        String version = "";
        try {
            version = getContext().getPackageManager().getPackageInfo(getContext().getPackageName(), 0).versionName;
        } catch (android.content.pm.PackageManager.NameNotFoundException ignored) {}
        call.resolve(new JSObject().put("appVersion", version).put("widgetProtocol", 1));
    }

    @PluginMethod
    public void permissions(PluginCall call) {
        if (OriginGuard.check(this, call)) call.resolve(permissionsPayload());
    }

    @PluginMethod
    public void requestPermission(PluginCall call) {
        if (!OriginGuard.check(this, call)) return;
        if (!"notifications".equals(call.getString("permission"))) {
            call.resolve(new JSObject().put("state", "unavailable")); return;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && getPermissionState("notifications") != PermissionState.GRANTED) {
            requestPermissionForAlias("notifications", call, "didRequestNotifications");
        } else didRequestNotifications(call);
    }

    @PermissionCallback
    private void didRequestNotifications(PluginCall call) {
        call.resolve(new JSObject().put("state", notificationState()));
        notifyListeners("permissionsChanged", permissionsPayload());
    }

    // Compatibility with old Web clients: never blanket-request any permissions.
    @PluginMethod
    public void requestAll(PluginCall call) { permissions(call); }

    @PluginMethod
    public void setAuth(final PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        // SERVER_ORIGIN: baseUrl из JS игнорируем — иначе токен можно было увести на чужой сервер.
        final String token = call.getString("token");
        if (getActivity() != null) getActivity().runOnUiThread(() -> {
            if (!java.util.Objects.equals(token, authSessionToken)) dismissPreview();
            authSessionToken = token;
        });
        final Context context = getContext();
        // EncryptedSharedPreferences/Keystore на главном потоке даёт рывки/ANR.
        arm(call, 20_000, () -> settle(call, new JSObject()));
        safeBackground(() -> {
            try {
                PhoneAuthStore.save(context, token);
            } catch (Throwable error) {
                Log.w(TAG, "Не удалось сохранить auth: " + error.getClass().getSimpleName());
            }
            settle(call, new JSObject());
        });
    }

    @PluginMethod
    public void getPushToken(final PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        final Context context = getContext();
        try {
            if (FirebaseApp.getApps(context).isEmpty()) {
                settle(call, tokenResult(null));
                return;
            }
            arm(call, 20_000, () -> settle(call, tokenResult(null)));
            FirebaseMessaging.getInstance().getToken().addOnCompleteListener(task -> {
                String token = null;
                try {
                    token = task.isSuccessful() ? task.getResult() : null;
                } catch (Throwable ignored) {
                    // токен не получен
                }
                if (token != null && !token.isEmpty()) {
                    context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                            .edit().putString(KEY_PUSH_TOKEN, token).apply();
                }
                settle(call, tokenResult(token));
            });
        } catch (Throwable error) {
            Log.w(TAG, "FCM недоступен: " + error.getClass().getSimpleName());
            settle(call, tokenResult(null));
        }
    }

    private static JSObject tokenResult(String token) {
        JSObject ret = new JSObject();
        ret.put("token", token == null ? (Object) JSONObject.NULL : token);
        return ret;
    }

    @PluginMethod
    public void showNotification(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        Integer id = call.getInt("id");
        // NO_JS_CONFIRM: уведомления с кнопками «Разрешить/Отклонить» приходят только из FCM
        // (PhoneFirebaseService). Из JS — только информационные, чтобы нельзя было подделать запрос.
        String type = call.getString("type", "completed");
        if ("confirm".equals(type)) {
            type = "completed";
        }
        NotificationHelper.show(
                getContext(),
                id,
                type,
                call.getString("title", ""),
                call.getString("body", ""),
                null,
                call.getString("taskId"),
                call.getString("chatId"),
                Boolean.TRUE.equals(call.getBoolean("dangerous", false)));
        call.resolve();
    }

    @PluginMethod
    public void cancelNotification(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        NotificationHelper.cancel(getContext(), call.getString("actionId"), call.getString("taskId"));
        call.resolve();
    }

    @PluginMethod
    public void getLaunchNotification(PluginCall call) {
        if (!OriginGuard.check(this, call)) {
            return;
        }
        JSObject data = launchNotification;
        launchNotification = null;
        call.resolve(data == null ? new JSObject() : data);
    }

}
