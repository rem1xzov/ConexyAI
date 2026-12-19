import { useState, useRef } from "react";
import { ComputerLive } from "./ComputerLive";
import { useTranslation } from "react-i18next";
import type { TurnToolBlock, TurnBlock } from "../types/chat";
import "./ComputerView.css";

export function isComputerStep(b: TurnBlock): b is TurnToolBlock {
  return (
    b.type === "tool" &&
    /^(computer_|window_|browser_|screen_capture$|page_screenshot$|take_screenshot$)/.test(
      b.name,
    )
  );
}
const labels: Record<string, [string, string]> = {
  click: ["Щелчок мышью", "Click"],
  drag: ["Перетаскивание", "Drag"],
  move: ["Движение указателя", "Move pointer"],
  scroll: ["Прокрутка", "Scroll"],
  type: ["Ввод текста", "Type text"],
  key: ["Нажатие клавиш", "Press keys"],
  open: ["Открытие", "Open"],
  close: ["Закрытие", "Close"],
  list: ["Список окон", "List windows"],
  focus: ["Переход к окну", "Focus window"],
  wait: ["Ожидание", "Wait"],
  extract: ["Чтение страницы", "Read page"],
  console: ["Чтение консоли", "Read console"],
  screen: ["Снимок экрана", "Screen capture"],
};
export function ComputerView({
  steps,
  task,
  frames,
  live,
  stopped,
  onStop,
}: {
  task?: string;
  steps: TurnToolBlock[];
  frames: string[];
  live: boolean;
  stopped: boolean;
  onStop?: () => void;
}) {
  const { i18n } = useTranslation();
  const en = i18n.language?.startsWith("en");
  const l = (ru: string, eng: string) => (en ? eng : ru);
  const [selected, select] = useState<number | null>(null);
  const [hidden, hide] = useState(false);
  const dialog = useRef<HTMLDialogElement>(null);
  const last = frames.length - 1;
  const index = Math.min(selected ?? last, last);
  const step = steps[steps.length - 1];
  const action = step.name.replace(/^[^_]+_/, "");
  const key =
    (
      {
        keys: "key",
        press: "key",
        wait_for: "wait",
        screenshot: "screen",
        capture: "screen",
      } as Record<string, string>
    )[action] ?? action;
  const label = labels[key]?.[en ? 1 : 0] ?? l("Действие", "Action");
  const status = stopped
    ? l("Остановлено", "Stopped")
    : step.status === "error"
      ? l("Ошибка", "Error")
      : step.status === "rejected"
        ? l("Отклонено", "Rejected")
        : step.status === "pending_approval" && live
          ? l("Нужно разрешение", "Approval needed")
          : step.status === "success"
            ? l("Выполнено", "Done")
            : step.status === "running" && live
              ? l("В процессе", "Running")
              : l("Нет подтверждения", "Unconfirmed");
  const preview = (
    <img
      src={"data:image/jpeg;base64," + frames[index]}
      alt={l("Снимок экрана", "Screenshot") + " " + (index + 1)}
    />
  );
  const nav = (
    <div className="cv-row">
      <button
        disabled={index <= 0}
        aria-label={l("Предыдущий снимок", "Previous screenshot")}
        onClick={() => select(index - 1)}
      >
        ←
      </button>
      <span>
        {index + 1} / {frames.length}
      </span>
      <button
        disabled={index >= last}
        aria-label={l("Следующий снимок", "Next screenshot")}
        onClick={() => select(index + 1 === last ? null : index + 1)}
      >
        →
      </button>
      {selected !== null && (
        <button onClick={() => select(null)}>
          {l("К последнему", "Latest")}
        </button>
      )}
    </div>
  );
  return (
    <section className="cv-panel" aria-label="Computer Use">
      <div className="cv-row">
        <strong>{l("Работа за компьютером", "Computer use")}</strong>
        {live && onStop && (
          <button className="cv-stop" onClick={onStop}>
            ■ {l("Остановить", "Stop")}
          </button>
        )}
      </div>
      <div role="status">
        {/^browser_|^take_screenshot$/.test(step.name)
          ? l("Серверный браузер", "Server browser")
          : l("Ваш ПК", "Your PC")}{" "}
        · {l("Шаг", "Step")} {steps.length} · {label} · {status}
      </div>
      {live && task && <ComputerLive key={task} task={task} en={en} />}
      {last < 0 ? (
        <small>
          {l("Снимки экрана пока не поступали", "No screenshots received")}
        </small>
      ) : (
        <>
          <div className="cv-row">
            <small>{l("Снимки по ходу работы", "Progress snapshots")}</small>
            <button onClick={() => hide(!hidden)}>
              {hidden ? l("Показать", "Show") : l("Скрыть", "Hide")}
            </button>
          </div>
          {!hidden && (
            <>
              <button
                className="cv-preview"
                aria-label={l("Увеличить снимок", "Expand screenshot")}
                onClick={() => dialog.current?.showModal()}
              >
                {preview}
              </button>
              {nav}
              <dialog
                ref={dialog}
                onKeyDown={(e) => {
                  if (e.key === "ArrowLeft" && index > 0) select(index - 1);
                  if (e.key === "ArrowRight")
                    select(index + 1 >= last ? null : index + 1);
                }}
              >
                <div className="cv-row">
                  {nav}
                  <button onClick={() => dialog.current?.close()}>
                    {l("Закрыть", "Close")}
                  </button>
                </div>
                {preview}
              </dialog>
            </>
          )}
        </>
      )}
    </section>
  );
}
