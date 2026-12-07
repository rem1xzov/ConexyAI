# OPENCODE_TUI: превью консольного кадра: ANSI-лог -> HTML (моноширинный, фон темы opencode).
# Простой эмулятор терминала: \r, \n, ESC[2K / ESC[K / ESC[J и SGR (38;2/48;2/38;5/48;5/1/4/0).
import html
import re
import sys

SRC = sys.argv[1]
DST = sys.argv[2]
WIDTH = int(sys.argv[3]) if len(sys.argv) > 3 else 100

rows = []  # list of list of (char, fg, bg, bold, underline)
cur = 0
col = 0
fg = None
bg = None
bold = False
under = False


def cell(ch):
    return [ch, fg, bg, bold, under]


def ensure(r):
    while len(rows) <= r:
        rows.append([cell(' ') for _ in range(WIDTH)])


def put(ch):
    global col
    ensure(cur)
    if col >= WIDTH:
        return
    rows[cur][col] = cell(ch)
    col += 1


# xterm 256 -> rgb (grayscale + cube + standard)
def xterm(idx):
    if idx < 16:
        base = ['#000000', '#800000', '#008000', '#808000', '#000080', '#800080', '#008080', '#c0c0c0',
                '#808080', '#ff0000', '#00ff00', '#ffff00', '#0000ff', '#ff00ff', '#00ffff', '#ffffff']
        return base[idx]
    if idx < 232:
        v = idx - 16
        r = v // 36
        g = (v % 36) // 6
        b = v % 6
        conv = lambda x: 0 if x == 0 else 55 + x * 40
        return '#%02x%02x%02x' % (conv(r), conv(g), conv(b))
    g = 8 + (idx - 232) * 10
    return '#%02x%02x%02x' % (g, g, g)


def span(key, text):
    f, b, bo, un = key
    st = []
    if f:
        st.append('color:%s' % f)
    if b:
        st.append('background:%s' % b)
    if bo:
        st.append('font-weight:700')
    if un:
        st.append('text-decoration:underline')
    if not st:
        return html.escape(text)
    return '<span style="%s">%s</span>' % (';'.join(st), html.escape(text))


data = open(SRC, 'rb').read().decode('utf-8', errors='replace')
i = 0
n = len(data)
while i < n:
    ch = data[i]
    if ch == '\x1b':
        m = re.match(r'\x1b\[([0-9;]*)([A-Za-z])', data[i:])
        if m:
            params, cmd = m.group(1), m.group(2)
            if cmd == 'm':
                ps = [int(p) if p else 0 for p in params.split(';')] if params else [0]
                k = 0
                while k < len(ps):
                    p = ps[k]
                    if p == 0:
                        fg = bg = None
                        bold = under = False
                    elif p == 1:
                        bold = True
                    elif p == 4:
                        under = True
                    elif p == 22:
                        bold = False
                    elif p == 24:
                        under = False
                    elif p == 38 or p == 48:
                        mode = ps[k + 1] if k + 1 < len(ps) else 5
                        if mode == 2 and k + 4 < len(ps):
                            rgb = '#%02x%02x%02x' % (ps[k + 2], ps[k + 3], ps[k + 4])
                            if p == 38:
                                fg = rgb
                            else:
                                bg = rgb
                            k += 4
                        elif mode == 5 and k + 2 < len(ps):
                            idx = ps[k + 2]
                            rgb = xterm(idx)
                            if p == 38:
                                fg = rgb
                            else:
                                bg = rgb
                            k += 2
                    elif 30 <= p <= 37:
                        fg = ['#000', '#c53b53', '#7fd88f', '#e5c07b', '#5c9cf5', '#9d7cd8', '#56b6c2', '#eeeeee'][p - 30]
                    elif p == 39:
                        fg = None
                    elif 40 <= p <= 47:
                        bg = ['#000', '#c53b53', '#7fd88f', '#e5c07b', '#5c9cf5', '#9d7cd8', '#56b6c2', '#eeeeee'][p - 40]
                    elif p == 49:
                        bg = None
                    k += 1
            elif cmd == 'K':
                ensure(cur)
                mode = int(params) if params else 0
                if mode == 0:
                    for c in range(col, WIDTH):
                        rows[cur][c] = cell(' ')
                elif mode == 2:
                    rows[cur] = [cell(' ') for _ in range(WIDTH)]
            elif cmd == 'J':
                mode = int(params) if params else 0
                if mode == 0:
                    ensure(cur)
                    for c in range(col, WIDTH):
                        rows[cur][c] = cell(' ')
                    for r in range(cur + 1, len(rows)):
                        rows[r] = [cell(' ') for _ in range(WIDTH)]
            i += m.end()
            continue
        i += 1
        continue
    if ch == '\r':
        col = 0
    elif ch == '\n':
        cur += 1
        col = 0
    elif ch == '\t':
        put(' ')
        put(' ')
        put(' ')
        put(' ')
    elif ch >= ' ':
        put(ch)
    i += 1

out = []
out.append('<!doctype html><meta charset="utf-8"><style>')
out.append('body{margin:0;background:#0a0a0a;padding:28px 32px;}')
out.append('pre{font:13px/1.45 "Cascadia Mono",Consolas,"JetBrains Mono",monospace;color:#eeeeee;margin:0;}')
out.append('span{white-space:pre;}')
out.append('</style><pre>')
for row in rows:
    # trim trailing spaces
    last = len(row)
    while last > 0 and row[last - 1][0] == ' ' and row[last - 1][2] is None:
        last -= 1
    line = []
    run = None
    runtext = []
    for c in range(last):
        ch, f, b, bo, un = row[c]
        key = (f, b, bo, un)
        if key != run:
            if run is not None:
                line.append(span(run, ''.join(runtext)))
            run = key
            runtext = []
        runtext.append(ch)
    if run is not None:
        line.append(span(run, ''.join(runtext)))
    out.append(''.join(line) + '\n')
out.append('</pre>')

open(DST, 'w', encoding='utf-8').write(''.join(out))
print('rows:', len(rows))