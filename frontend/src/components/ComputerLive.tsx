import { useEffect, useState, useRef } from "react";
import http from "../api/client";
type State = {
  paused: boolean;
  executing: boolean;
  revision: number;
  target: "desktop" | "browser" | null;
};
type Frame = {
  image: string;
  marker?: { x: number; y: number; width: number; height: number };
};
export function ComputerLive({ task, en }: { task: string; en?: boolean }) {
  const url = "/computer/" + task;
  const [state, set] = useState<State>();
  const [watch, toggle] = useState<State["target"]>(null);
  const [frame, show] = useState<Frame>();
  const [busy, wait] = useState(false);
  const [error, fail] = useState("");
  const [offline, disconnect] = useState(false);
  const view = useRef<HTMLDivElement>(null);
  const l = (ru: string, eng: string) => (en ? eng : ru);
  const target = state?.target;
  const browser = target === "browser";
  const manual = state?.paused && !state.executing && !busy && !offline;
  const update = (s: State) =>
    set((old) => (old && old.revision > s.revision ? old : s));
  useEffect(() => {
    const ctrl = new AbortController();
    let timer: number;
    async function poll() {
      try {
        const r = await http.get<State>(url, {
          signal: ctrl.signal,
          timeout: 5000,
        });
        if (!ctrl.signal.aborted) {
          update(r.data);
          disconnect(false);
        }
      } catch {
        if (!ctrl.signal.aborted) disconnect(true);
      }
      if (!ctrl.signal.aborted) timer = window.setTimeout(poll, 1200);
    }
    void poll();
    return () => {
      ctrl.abort();
      clearTimeout(timer);
    };
  }, [url]);
  useEffect(() => {
    if (!watch || watch !== target || offline) {
      toggle(null);
      show(undefined);
      return;
    }
    const ctrl = new AbortController();
    let timer: number,
      misses = 0;
    function stop() {
      toggle(null);
      show(undefined);
    }
    function unavailable() {
      stop();
      fail(
        browser
          ? l("Страница недоступна", "Page unavailable")
          : l(
              "Нет кадров. Проверьте подключение, версию клиента и разрешение управления ПК.",
              "Check desktop connection, version and control permission.",
            ),
      );
    }
    async function next() {
      if (document.hidden) {
        stop();
        return;
      }
      try {
        const r = await http.post<Frame>(
          url + "/frame/" + watch,
          {},
          { signal: ctrl.signal, timeout: 10000 },
        );
        if (ctrl.signal.aborted) return;
        if (r.data?.image) {
          show(r.data);
          misses = 0;
        } else if (++misses >= 3) {
          unavailable();
          return;
        }
      } catch {
        if (!ctrl.signal.aborted) unavailable();
        return;
      }
      timer = window.setTimeout(next, 400);
    }
    const visibility = () => {
      if (document.hidden) stop();
    };
    document.addEventListener("visibilitychange", visibility);
    void next();
    return () => {
      ctrl.abort();
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", visibility);
    };
  }, [watch, target, offline, url, en]);
  async function send(input?: Record<string, unknown>) {
    if (!state || busy || offline) return;
    wait(true);
    fail("");
    try {
      const r = await http.post<State>(
        url + (input ? "/input" : ""),
        { revision: state.revision, ...(input ?? { pause: !state.paused }) },
        { timeout: 10000 },
      );
      update(r.data);
      if (input) show(undefined);
    } catch {
      fail(
        l(
          "Действие не подтверждено. Проверьте состояние перед повтором.",
          "Action unconfirmed. Check before retrying.",
        ),
      );
    } finally {
      wait(false);
    }
  }
  const box = frame?.marker;
  return (
    <div className="cv-live">
      <div className="cv-row">
        <button
          disabled={
            !state || busy || offline || !!(state.paused && state.executing)
          }
          onClick={() => void send()}
        >
          {state?.paused
            ? l("Продолжить", "Resume")
            : l("Пауза и перехват", "Pause and take over")}
        </button>
        {target && (
          <button
            disabled={offline}
            aria-pressed={watch === target}
            onClick={() => {
              if (
                !watch &&
                !browser &&
                !confirm(
                  l(
                    "Передавать весь экран ПК через сервер в этот чат до отключения трансляции или скрытия вкладки?",
                    "Share your entire PC screen via the server until stopped or the tab is hidden?",
                  ),
                )
              )
                return;
              fail("");
              show(undefined);
              toggle(watch ? null : target);
            }}
          >
            {watch
              ? l("Выключить эфир", "End live view")
              : l("Смотреть вживую", "Watch live")}
          </button>
        )}
      </div>
      <small role="status">
        {offline
          ? l(
              "Связь потеряна. Пауза не подтверждена.",
              "Disconnected. Pause unconfirmed.",
            )
          : state?.paused
            ? manual
              ? browser
                ? l(
                    "Управление у вас. Включите эфир и нажмите на страницу.",
                    "You have control. Start live view and click the page.",
                  )
                : l(
                    "Управление у вас. Действуйте на своём ПК.",
                    "You have control on your PC.",
                  )
              : l(
                  "Дождитесь завершения текущего действия…",
                  "Waiting for current action…",
                )
            : ""}
      </small>
      {error && <small role="alert">{error}</small>}
      {watch && watch === target && (
        <div ref={view} className="cv-stream">
          <div className="cv-row">
            <strong>
              {browser ? l("Браузер", "Browser") : l("Экран ПК", "Desktop")}
            </strong>
            <button
              onClick={() =>
                document.fullscreenElement
                  ? void document.exitFullscreen()
                  : void view.current?.requestFullscreen?.()
              }
            >
              {l("Полный экран", "Fullscreen")}
            </button>
            <button
              disabled={busy || offline || !!(state?.paused && state.executing)}
              onClick={() => void send()}
            >
              {state?.paused ? l("Продолжить", "Resume") : l("Пауза", "Pause")}
            </button>
          </div>
          {frame ? (
            <div className="cv-surface">
              <img
                draggable={false}
                style={{ cursor: manual && browser ? "crosshair" : "default" }}
                alt={l("Трансляция", "Live view")}
                src={
                  "data:image/" +
                  (browser ? "jpeg" : "png") +
                  ";base64," +
                  frame.image
                }
                onClick={(e) => {
                  if (!manual || !browser) return;
                  const r = e.currentTarget.getBoundingClientRect();
                  void send({
                    x: Math.floor(((e.clientX - r.left) * 1280) / r.width),
                    y: Math.floor(((e.clientY - r.top) * 800) / r.height),
                  });
                }}
              />
              {box && (
                <i
                  style={{
                    left: box.x / 12.8 + "%",
                    top: box.y / 8 + "%",
                    width: box.width / 12.8 + "%",
                    height: box.height / 8 + "%",
                  }}
                />
              )}
            </div>
          ) : (
            <small>{l("Получаю кадр…", "Receiving frame…")}</small>
          )}
          {manual && browser && frame && (
            <form
              className="cv-row"
              onSubmit={(e) => {
                e.preventDefault();
                const text = new FormData(e.currentTarget).get("text");
                if (text) void send({ text });
              }}
            >
              <input
                name="text"
                maxLength={2000}
                autoComplete="off"
                placeholder={l(
                  "Текст для активного поля",
                  "Text for focused field",
                )}
              />
              <button>{l("Вставить", "Insert")}</button>
              {[
                "Tab",
                "Enter",
                "Escape",
                "Backspace",
                "ArrowUp",
                "ArrowDown",
              ].map((key) => (
                <button
                  type="button"
                  key={key}
                  onClick={() => void send({ key })}
                >
                  {key}
                </button>
              ))}
            </form>
          )}
        </div>
      )}
    </div>
  );
}
