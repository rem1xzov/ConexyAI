// Fragments never reach nginx. Old chat, share and legal links belong to the SPA.
function openLegacyLink() {
  if (location.hash.startsWith('#/')) location.replace('https://conexyai.ru/' + location.hash);
}
openLegacyLink();
addEventListener('hashchange', openLegacyLink);

const lines = document.querySelectorAll('.ticket h2, .ticket li');
const examples = [
  Array.from(lines, line => line.textContent),
  ['«Сравни две версии договора»', 'Открыл оба документа', 'Нашёл изменения в сроках поставки', 'Собрал отличия в таблицу'],
  ['«Каждую пятницу присылай отчёт»', 'Проверил подключение к GitHub', 'Собрал изменения за неделю', 'Отправил сводку в чат'],
];
const buttons = document.querySelectorAll('button');
buttons.forEach((button, index) => {
  button.onclick = () => {
    buttons.forEach(item => item.setAttribute('aria-pressed', String(item === button)));
    lines.forEach((line, i) => { line.textContent = examples[index][i]; });
  };
});
document.querySelector('.choices').hidden = false;

// Draw a static engraved landscape. Bound the bitmap even on high-density screens.
const canvas = document.querySelector('canvas');
const ctx = canvas.getContext('2d');
function landscape() {
  const scale = Math.min(devicePixelRatio, 2);
  const w = canvas.width = Math.min(2880, canvas.clientWidth * scale);
  const h = canvas.height = Math.min(1280, canvas.clientHeight * scale);
  ctx.scale(w / 1200, h / 500);
  let seed = 41;
  function random() {
    seed = seed * 16807 % 2147483647;
    return seed / 2147483647;
  }
  ctx.fillStyle = '#fff';
  for (let i = 0; i < 26000; i++) {
    const y = random() * 500;
    ctx.globalAlpha = random() * .28 + y / 1800;
    ctx.fillRect(random() * 1200, y, 1.3, 1);
  }
  ctx.globalAlpha = 1;
  const { sin, cos } = Math;
  const colors = ['#b2cbea', '#87b1df', '#548ac8', '#245d9f', '#113f7e', '#102f5e'];
  colors.forEach((color, i) => {
    ctx.fillStyle = color;
    ctx.strokeStyle = '#f2faff85';
    ctx.lineWidth = .85;
    for (let row = 0; row < 38; row++) {
      ctx.beginPath();
      for (let x = 0; x <= 1200; x += 3) {
        const t = x + 145 * i + row * 2;
        const y = 219 + 49 * i + row * 4 + 56 * sin(t / 145) + 22 * cos(t / 53)
          + 8 * sin(t / 21) + 3 * cos(t / 7) + random() * 2;
        ctx.lineTo(x, y);
      }
      ctx.stroke();
      ctx.lineTo(1200, 510);
      ctx.lineTo(0, 510);
      ctx.fill();
    }
  });
}
if (ctx) new ResizeObserver(landscape).observe(canvas);
