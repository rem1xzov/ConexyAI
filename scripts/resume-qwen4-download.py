# OPENCODE_TASK: докачка сплита Qwen4-35B-A3B UD-IQ2_XS через Python/OpenSSL.
# Windows curl (schannel) ловит SEC_E_DECRYPT_FAILURE на CDN HuggingFace — тот же обрыв,
# что и у прежнего агента. requests идёт через OpenSSL и держит Range-докачку с ретраями.
import hashlib
import os
import sys
import time
import urllib.request

DIR = r"D:\models\Qwen4-35B-A3B-abliterated-UD-IQ2_XS"
BASE = "https://huggingface.co/SC117/Qwen4-35B-A3B-abliterated-UD-GGUF/resolve/main/"
PARTS = [
    ("UD-IQ2_XS/Qwen4-35B-A3B-abliterated-UD-IQ2_XS-00001-of-00002.gguf", 12954108000,
     "6a87c51d3d7480882821c2afeceff9df9791484526e0caacbc729d20dc4087bb"),
    ("UD-IQ2_XS/Qwen4-35B-A3B-abliterated-UD-IQ2_XS-00002-of-00002.gguf", 11520258240,
     "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4"),
    ("mmproj-BF16.gguf", 902822144,
     "db3ccef727493272bd338ca87a3e186caaf5fe442118de1c561f7e07ac15a70e"),
]


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 22), b""):
            h.update(chunk)
    return h.hexdigest()


def download(rel, size, want_sha):
    out = os.path.join(DIR, os.path.basename(rel))
    url = BASE + rel
    for attempt in range(1, 61):
        have = os.path.getsize(out) if os.path.exists(out) else 0
        if have >= size:
            break
        print(f"{os.path.basename(rel)} attempt {attempt}: {have}/{size}", flush=True)
        headers = {"Range": f"bytes={have}-"} if have else {}
        try:
            req = urllib.request.Request(url, headers=headers)
            with urllib.request.urlopen(req, timeout=90) as r:
                if have and r.status == 200:
                    # сервер проигнорировал Range — начинаем заново, иначе склеим мусор
                    have = 0
                mode = "ab" if have else "wb"
                with open(out, mode) as f:
                    while True:
                        chunk = r.read(1 << 20)
                        if not chunk:
                            break
                        f.write(chunk)
        except Exception as e:  # noqa: BLE001 - ретрай любой транспортной ошибки
            print(f"  transport error: {e}", flush=True)
            time.sleep(min(30, 3 * attempt))
            continue
        now = os.path.getsize(out)
        print(f"  now {now}/{size}", flush=True)
        if now >= size:
            break
        time.sleep(3)
    final = os.path.getsize(out)
    ok = final == size
    if ok and want_sha:
        got = sha256(out)
        ok = got == want_sha
        print(f"sha256 {'OK' if ok else 'MISMATCH ' + got}", flush=True)
    print(f"DONE {os.path.basename(rel)}: {final}/{size} {'OK' if ok else 'FAIL'}", flush=True)
    return ok


if __name__ == "__main__":
    only = sys.argv[1:] or None
    results = []
    for rel, size, sha in PARTS:
        if only and os.path.basename(rel) not in only:
            continue
        results.append(download(rel, size, sha))
    print("ALL OK" if all(results) else "SOME FAILED", flush=True)