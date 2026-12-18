package conexy.app;

import android.Manifest;
import android.content.Context;
import android.content.pm.PackageManager;
import android.os.Bundle;
import android.util.Log;
import android.view.inputmethod.InputMethodManager;
import android.webkit.PermissionRequest;
import android.webkit.WebView;

import androidx.core.content.ContextCompat;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowInsetsCompat;
import androidx.webkit.WebViewFeature;

import com.getcapacitor.BridgeActivity;
import com.getcapacitor.BridgeWebChromeClient;
import com.getcapacitor.CapConfig;
import com.getcapacitor.WebViewListener;

/**
 * MEDIA_PERMISSIONS: WebView по умолчанию не отдаёт getUserMedia ни за камеру, ни за микрофон,
 * даже когда приложение получило системные разрешения. Без этого голосовой ввод не работает,
 * и система даже не показывает запрос пользователю.
 *
 * <p>Разрешение Android запрашивается лениво, в момент первого getUserMedia: платформа сама
 * показывает диалог и не спрашивает о микрофоне тех, кто им не пользуется.
 *
 * <p>SAFE_AREA: Android 15 рисует WebView во весь экран (edge-to-edge), а env(safe-area-inset-*)
 * внутри WebView на Android остаётся нулевым — шапка уезжала под статус-бар, а композер под
 * полосу жестов. Отсюда отступы системных панелей уходят в CSS переменными --safe-*.
 *
 * <p>BRIDGE_FAIL_CLOSED: привилегированные локальные плагины (инструменты телефона, установка APK,
 * микрофон, открытие файлов) регистрируются ТОЛЬКО когда мост Capacitor реально работает через
 * WebMessageListener (проверка главного фрейма + разрешённые origin). Иначе MessageHandler
 * Capacitor'а откатывается на addJavascriptInterface("androidBridge"), который виден и вложенным
 * iframe, а OriginGuard проверяет только URL верхнего документа. Подробности — в MOBILE.md.
 */
public class MainActivity extends BridgeActivity {

    private static final String TAG = "ConexyBridge";

    private static final int MEDIA_REQUEST = 4211;

    private PermissionRequest pendingRequest;
    private boolean pendingMediaCanceled;

    private int safeTopPx;
    private int safeBottomPx;
    private int safeLeftPx;
    private int safeRightPx;
    private int keyboardPx;
    private boolean insetsKnown;
    /** KEYBOARD_RESTORE: когда клавиатура в последний раз спряталась (uptime, мс). */
    private long imeHiddenAt;
    /** KEYBOARD_RESTORE: человек печатал, когда окно потеряло фокус (шторка, системный диалог). */
    private boolean typingWhenFocusLost;
    /** Клавиатура, спрятанная за это время до потери фокуса, — это система убрала её вместе со шторкой. */
    private static final long IME_HIDE_GRACE_MS = 1000;

    @Override
    public void onCreate(Bundle savedInstanceState) {
        // APK_UPDATER / VOICE_INPUT: локальные плагины регистрируются до создания Bridge.
        // BRIDGE_FAIL_CLOSED: только если мост — WebMessageListener (главный фрейм + origin-правила).
        // При fallback Capacitor'а на addJavascriptInterface интерфейс виден вложенным iframe, а
        // OriginGuard проверяет лишь URL верхнего документа, поэтому привилегированные плагины в
        // таком режиме НЕ регистрируются: лучше потерять инструменты телефона на старом WebView,
        // чем дать чужому JS доступ к телефону. Веб-клиент и остальные плагины Capacitor работают.
        if (isSecureBridgeAvailable()) {
            registerPlugin(ApkUpdaterPlugin.class);
            registerPlugin(SpeechInputPlugin.class);
            // PHONE_AGENT: инструменты телефона, разрешения, уведомления и push.
            registerPlugin(PhoneAgentPlugin.class);
            // ATTACHMENT_ORIGINALS: открыть отправленный в чат файл в системном приложении.
            registerPlugin(FileOpenerPlugin.class);
        } else {
            Log.w(TAG, "Legacy Capacitor bridge (addJavascriptInterface): privileged plugins are NOT registered");
        }
        super.onCreate(savedInstanceState);

        WebView webView = getBridge().getWebView();
        if (webView == null) {
            return;
        }

        // SAFE_AREA: новая страница ещё не знает своих отступов — отдаём их после каждой загрузки.
        getBridge().addWebViewListener(new WebViewListener() {
            @Override
            public void onPageLoaded(WebView view) {
                pushSafeArea(view);
            }
        });

        // SAFE_AREA: слушатель висит на WebView, а не на окне: он срабатывает после того, как
        // Capacitor разместил WebView, и обновляется при повороте и показе/скрытии клавиатуры.
        ViewCompat.setOnApplyWindowInsetsListener(webView, (view, windowInsets) -> {
            Insets bars = windowInsets.getInsets(
                    WindowInsetsCompat.Type.systemBars() | WindowInsetsCompat.Type.displayCutout());
            safeTopPx = bars.top;
            safeBottomPx = bars.bottom;
            safeLeftPx = bars.left;
            safeRightPx = bars.right;
            // KEYBOARD: экранная клавиатура. Если WebView уже сжат системой, эти отступы нулевые,
            // и CSS берёт видимую высоту из visualViewport — обе оценки сходятся в min().
            int ime = windowInsets.getInsets(WindowInsetsCompat.Type.ime()).bottom;
            if (keyboardPx > 0 && ime == 0) {
                imeHiddenAt = android.os.SystemClock.uptimeMillis();
                // T9_POPUP: плашка подсказок клавиатуры («легально / Удалить») — окно Chromium, привязанное
                // к координатам слова при открытой клавиатуре. Когда клавиатура прячется и композер
                // уезжает вниз, она оставалась висеть посреди экрана. Потеря фокуса WebView закрывает
                // все его всплывающие окна; фокус сразу возвращаем, чтобы тапы работали как прежде.
                webView.post(() -> {
                    if (webView.hasFocus() && hasWindowFocus()) {
                        webView.clearFocus();
                        webView.requestFocus();
                    }
                });
            }
            keyboardPx = ime;
            insetsKnown = true;
            pushSafeArea(webView);
            // Высота WebView могла ещe не пересчитаться в этом кадре — повторяем после раскладки.
            webView.post(() -> pushSafeArea(webView));
            // Insets не поглощаем: WebView рисуется во весь экран, отступы нам нужны только в CSS.
            return windowInsets;
        });
        ViewCompat.requestApplyInsets(webView);
    }

    @Override
    public void onStart() {
        super.onStart();
        WebView webView = getBridge().getWebView();
        if (webView == null) {
            return;
        }

        webView.setWebChromeClient(new BridgeWebChromeClient(getBridge()) {
            @Override
            public void onPermissionRequest(final PermissionRequest request) {
                runOnUiThread(() -> {
                    // MEDIA_ORIGIN_GUARD: камеру и микрофон отдаём только нашему сайту (в т.ч. iframe чужого
                    // домена или случайный переход не должны получить доступ).
                    android.net.Uri origin = request.getOrigin();
                    if (origin == null || !OriginGuard.isTrustedUrl(origin.toString())) {
                        request.deny();
                        return;
                    }
                    if (pendingRequest != null) {
                        request.deny();
                        return;
                    }
                    java.util.List<String> missing = new java.util.ArrayList<>();
                    for (String resource : request.getResources()) {
                        if (PermissionRequest.RESOURCE_AUDIO_CAPTURE.equals(resource)
                                && !hasPermission(Manifest.permission.RECORD_AUDIO)
                                && !missing.contains(Manifest.permission.RECORD_AUDIO)) {
                            missing.add(Manifest.permission.RECORD_AUDIO);
                        }
                        if (PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(resource)
                                && !hasPermission(Manifest.permission.CAMERA)
                                && !missing.contains(Manifest.permission.CAMERA)) {
                            missing.add(Manifest.permission.CAMERA);
                        }
                    }
                    if (!missing.isEmpty()) {
                        pendingRequest = request;
                        pendingMediaCanceled = false;
                        requestPermissions(missing.toArray(new String[0]), MEDIA_REQUEST);
                        return;
                    }
                    finishMediaRequest(request);
                });
            }

            @Override
            public void onPermissionRequestCanceled(PermissionRequest request) {
                runOnUiThread(() -> {
                    if (pendingRequest == request) pendingMediaCanceled = true;
                });
            }
        });
    }

    /**
     * KEYBOARD_RESTORE: шторка уведомлений забирает фокус окна и прячет клавиатуру. Когда фокус
     * вернулся, страница сама решает, печатал ли человек до этого (useKeyboardRestore), и возвращает
     * фокус в композер. Программный focus() в WebView не всегда поднимает клавиатуру, поэтому
     * после его просим IME явно.
     */
    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (!hasFocus) {
            // Система часто прячет клавиатуру чуть РАНЬШЕ, чем окно теряет фокус, поэтому считаем
            // «печатал» и когда она спряталась только что.
            long sinceHidden = android.os.SystemClock.uptimeMillis() - imeHiddenAt;
            typingWhenFocusLost = keyboardPx > 0 || sinceHidden < IME_HIDE_GRACE_MS;
            return;
        }
        boolean restore = typingWhenFocusLost;
        typingWhenFocusLost = false;
        if (!restore) {
            return;
        }
        WebView webView = getBridge() != null ? getBridge().getWebView() : null;
        if (webView == null) {
            return;
        }
        webView.evaluateJavascript(
                "(function(){try{return !!(window.__conexyRestoreKeyboard&&window.__conexyRestoreKeyboard());}catch(e){return false;}})()",
                result -> {
                    if (!"true".equals(result)) {
                        return;
                    }
                    // Страница фокусирует поле через кадр + 30 мс — даём ей успеть.
                    webView.postDelayed(() -> {
                        webView.requestFocus();
                        InputMethodManager imm = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
                        if (imm != null) {
                            imm.showSoftInput(webView, InputMethodManager.SHOW_IMPLICIT);
                        }
                        // На части прошивок SHOW_IMPLICIT игнорируется — просим клавиатуру ещё и через insets.
                        androidx.core.view.WindowInsetsControllerCompat controller =
                                androidx.core.view.WindowCompat.getInsetsController(getWindow(), webView);
                        controller.show(WindowInsetsCompat.Type.ime());
                    }, 120);
                });
    }

    /** Отдаёт CSS отступы системных панелей в тех же px, в которых считает WebView. */
    private void pushSafeArea(WebView webView) {
        if (!insetsKnown) {
            return;
        }
        float density = getResources().getDisplayMetrics().density;
        String js = "(function(){var s=document.documentElement.style;"
                + "s.setProperty('--safe-top','" + Math.round(safeTopPx / density) + "px');"
                + "s.setProperty('--safe-bottom','" + Math.round(safeBottomPx / density) + "px');"
                + "s.setProperty('--safe-left','" + Math.round(safeLeftPx / density) + "px');"
                + "s.setProperty('--safe-right','" + Math.round(safeRightPx / density) + "px');"
                + "s.setProperty('--kb-native','" + Math.round(keyboardPx / density) + "px');"
                + "s.setProperty('--window-height','" + Math.round(webView.getHeight() / density) + "px');"
                + "})();";
        webView.evaluateJavascript(js, null);
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != MEDIA_REQUEST) return;
        PermissionRequest request = pendingRequest;
        pendingRequest = null;
        if (request != null && !pendingMediaCanceled) finishMediaRequest(request);
        pendingMediaCanceled = false;
    }

    private void finishMediaRequest(PermissionRequest request) {
        java.util.List<String> allowed = new java.util.ArrayList<>();
        for (String resource : request.getResources()) {
            boolean audioOk = PermissionRequest.RESOURCE_AUDIO_CAPTURE.equals(resource)
                    && hasPermission(Manifest.permission.RECORD_AUDIO);
            boolean videoOk = PermissionRequest.RESOURCE_VIDEO_CAPTURE.equals(resource)
                    && hasPermission(Manifest.permission.CAMERA);
            if (audioOk || videoOk) allowed.add(resource);
        }
        if (allowed.isEmpty()) request.deny();
        else request.grant(allowed.toArray(new String[0]));
    }

    private boolean hasPermission(String permission) {
        return ContextCompat.checkSelfPermission(this, permission) == PackageManager.PERMISSION_GRANTED;
    }

    /**
     * BRIDGE_FAIL_CLOSED: повторяет ровно то условие, по которому Capacitor 7 (MessageHandler)
     * регистрирует мост через WebMessageListener, а не через addJavascriptInterface:
     * поддержка {@code WebViewFeature.WEB_MESSAGE_LISTENER} И выключенный android.useLegacyBridge.
     *
     * <p>Загруженный конфиг отдаём Bridge через поле {@code config}, чтобы мост гарантированно
     * использовал его же, а не перечитывал файл; иначе проверка и реальный режим могли бы
     * разойтись. Остаётся редкий случай, когда addWebMessageListener бросает исключение уже
     * после успешной проверки, — его закрывает вторая линия защиты: фронтовый sandbox артефактов
     * без allow-scripts (frontend/src/utils/artifactSandbox.ts).
     */
    private boolean isSecureBridgeAvailable() {
        try {
            CapConfig loaded = CapConfig.loadDefault(getApplication());
            this.config = loaded;
            return WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER) && !loaded.isUsingLegacyBridge();
        } catch (RuntimeException error) {
            // Не смогли доказать, что мост безопасный, — считаем его legacy (fail-closed).
            Log.w(TAG, "Bridge capability check failed, treating bridge as legacy", error);
            return false;
        }
    }
}
