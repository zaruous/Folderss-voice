"""
한국어 실시간 받아쓰기 품질 시험: TTS로 만든 대사 음성(manifest.json + WAV)을 작업 프로세스(FolderssVoice.Worker listen)에 흘려 넣어
**말이 문장 단위로 끊겨 각각 글로 나오는지**(분리)와 줄별 글자 오류율(CER)·확정 지연을 잰다.

사용:
  python -I stt_eval.py --worker <FolderssVoice.Worker.exe> --models <모델 폴더> --audio <음성 폴더> --out <결과 폴더>
        [--realtime] [--with-lines] [--with-transcribe]

시험(기본):
  split-*         : solo.wav·dialogue.wav를 한 스트림으로 이어서 넣는다(실시간 받아쓰기와 같은 조건). final마다 작업 프로세스가 주는
                    소리 기준 시각(start·end)으로 정답 줄과 짝짓는다 → 줄마다 분리 결과(정확·합쳐짐·쪼개짐·누락), CER,
                    확정 지연(final end − 정답 줄 끝 = 끝점을 알아채는 데 걸린 소리 시간). 빠르게 넣어도 결과는 같다(결정적).
                    --realtime 이면 실제 속도로 넣어 계산 지연(final 도착 벽시계 − 소리 시각)도 잰다.
선택:
  --with-lines     : 줄 WAV마다 listen 한 번(입력을 닫아 확정) — 분리와 무관한 인식 자체 CER
  --with-transcribe: 자막 만들기(긴 녹음을 한 번에, 화자 분리 + 인식) — zipformer-ko / whisper / sensevoice
CER은 한글·숫자·영문만 남기고(띄어쓰기·문장부호 무시) 글자 단위 편집 거리 / 정답 글자 수.
"""
import argparse
import array
import json
import os
import re
import subprocess
import sys
import threading
import time
import wave

SECOND = None          # --second (2단계 모델: whisper·sensevoice)
LAST_REVISE = []       # 마지막 listen의 2단계 결과
END_SILENCE = None     # --end-silence (listen 끝점 쉼 초, 없으면 작업 프로세스 기본값)
KEEP = re.compile(r"[가-힣0-9a-z]")


def norm(text):
    return "".join(KEEP.findall((text or "").lower()))


def edits(a, b):
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i] + [0] * len(b)
        for j, cb in enumerate(b, 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb))
        prev = cur
    return prev[-1]


def cer(ref, hyp):
    r, h = norm(ref), norm(hyp)
    return edits(r, h), max(1, len(r))


def read_wav(path):
    with wave.open(path) as w:
        assert w.getsampwidth() == 2 and w.getnchannels() == 1, path + ": 16-bit 모노가 아님"
        rate = w.getframerate()
        pcm = array.array("h", w.readframes(w.getnframes()))
    return array.array("f", (v / 32768.0 for v in pcm)), rate


# ───────────────────────── 이 PC 실시간(listen) ─────────────────────────

def listen(worker, models, samples, rate, realtime=False):
    """samples를 listen에 넣고 (final 목록[(벽시계 초, 글, 소리 시작, 소리 끝)], 걸린 초)를 돌려준다. realtime이면 0.1초씩 실제 속도로."""
    m = models
    args = [worker, "listen", "--rate", str(rate),
            "--encoder", os.path.join(m, "ko-streaming-encoder.int8.onnx"), "--decoder", os.path.join(m, "ko-streaming-decoder.onnx"),
            "--joiner", os.path.join(m, "ko-streaming-joiner.int8.onnx"), "--tokens", os.path.join(m, "ko-streaming-tokens.txt")]
    if END_SILENCE:
        args += ["--end-silence", END_SILENCE]
    if SECOND:
        files = {"whisper": ("whisper-small-encoder.int8.onnx;whisper-small-decoder.int8.onnx", "whisper-small-tokens.txt"),
                 "sensevoice": ("sense-voice.int8.onnx", "sense-voice-tokens.txt")}[SECOND]
        args += ["--second", SECOND, "--second-model", ";".join(os.path.join(m, f) for f in files[0].split(";")),
                 "--second-tokens", os.path.join(m, files[1])]
        if not realtime:
            args += ["--second-backlog", "100000", "--second-wait", "600000"]     # 빨리 넣을 때 건너뛰지 않고 끝까지(정확도만 볼 때)
    p = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    finals, ready = [], threading.Event()
    revised = {}        # id → (벽시계 초, 글)
    ids = []
    t0 = [time.time()]

    def reader():
        for line in p.stdout:
            try:
                msg = json.loads(line.decode("utf-8"))
            except ValueError:
                continue
            if msg.get("type") == "ready":
                t0[0] = time.time()
                ready.set()
            elif msg.get("type") == "final":
                finals.append((time.time() - t0[0], msg.get("text", ""), msg.get("start"), msg.get("end")))
                ids.append(msg.get("id"))
            elif msg.get("type") == "revise":
                revised[msg.get("id")] = (time.time() - t0[0], msg.get("text", ""))
            elif msg.get("type") == "error":
                finals.append((time.time() - t0[0], "<error> " + msg.get("text", ""), None, None))
                ready.set()

    th = threading.Thread(target=reader, daemon=True)
    th.start()
    start = time.time()
    if realtime:
        ready.wait(60)      # 모델을 올린 뒤부터 실제 속도로(지연을 말 끝 기준으로 재려고)
    chunk = rate // 10
    for i in range(0, len(samples), chunk):
        p.stdin.write(samples[i:i + chunk].tobytes())
        if realtime:
            p.stdin.flush()
            target = t0[0] + (i + chunk) / rate
            delay = target - time.time()
            if delay > 0:
                time.sleep(delay)
    p.stdin.close()
    p.wait()
    th.join(5)
    LAST_REVISE.clear()
    if SECOND:
        out = []
        for f, i in zip(finals, ids):
            if i in revised:
                LAST_REVISE.append({"id": i, "first": f[1], "second": revised[i][1], "delay": round(revised[i][0] - f[0], 2)})
                f = (revised[i][0], revised[i][1], f[2], f[3])     # 벽시계는 바뀐 글이 온 때
            out.append(f)
        finals = out
    return finals, time.time() - start


def stream_lines(a, manifest):
    rows = []
    for f, lines in manifest["files"].items():
        for ln in lines:
            samples, rate = read_wav(os.path.join(a.audio, "lines", ln["id"] + ".wav"))
            finals, secs = listen(a.worker, a.models, samples, rate)
            hyp = " ".join(f[1] for f in finals)
            e, n = cer(ln["text"], hyp)
            rows.append({"id": ln["id"], "ref": ln["text"], "hyp": hyp, "edits": e, "chars": n, "seconds": round(secs, 2)})
            print(f"  {ln['id']:6} {e}/{n}  {hyp}", flush=True)
    return rows


def align(ref, hyp):
    """글자 정렬(편집 거리 역추적). [(ref 위치 또는 None, hyp 위치 또는 None)] — 같음·바꿈은 둘 다, 빠짐은 hyp None, 끼어듦은 ref None."""
    n, m = len(ref), len(hyp)
    d = [[0] * (m + 1) for _ in range(n + 1)]
    for i in range(n + 1):
        d[i][0] = i
    for j in range(m + 1):
        d[0][j] = j
    for i in range(1, n + 1):
        for j in range(1, m + 1):
            d[i][j] = min(d[i - 1][j] + 1, d[i][j - 1] + 1, d[i - 1][j - 1] + (ref[i - 1] != hyp[j - 1]))
    pairs, i, j = [], n, m
    while i > 0 or j > 0:
        if i > 0 and j > 0 and d[i][j] == d[i - 1][j - 1] + (ref[i - 1] != hyp[j - 1]):
            pairs.append((i - 1, j - 1)); i -= 1; j -= 1
        elif i > 0 and d[i][j] == d[i - 1][j] + 1:
            pairs.append((i - 1, None)); i -= 1
        else:
            pairs.append((None, j - 1)); j -= 1
    return pairs[::-1]


def split(a, manifest, name):
    """
    한 파일을 한 스트림으로 이어서 넣고(실시간 받아쓰기와 같은 조건) final이 정답 줄과 어떻게 대응하는지 본다.
    대응은 시각이 아니라 글자 정렬로 정한다(정답 전체 ↔ final 전체). final의 글자가 붙은 줄이 둘 이상이면 "합쳐짐"(줄 경계를 넘음),
    한 줄의 글자가 여러 final에 나뉘면 "나뉨"(줄 안 쉼에서 끊김 — 글은 그대로라 괜찮음), 글자가 하나도 안 나오면 "누락".
    줄별 CER은 정렬에서 그 줄에 속한 편집 수(끼어든 글자는 바로 앞 정답 글자의 줄로).
    """
    lines = manifest["files"][name]
    samples, rate = read_wav(os.path.join(a.audio, name))
    finals, secs = listen(a.worker, a.models, samples, rate, realtime=a.realtime)
    ref, ref_line = [], []
    for k, l in enumerate(lines):
        t = norm(l["text"])
        ref += list(t)
        ref_line += [k] * len(t)
    hyp, hyp_final = [], []
    for k, f in enumerate(finals):
        t = norm(f[1])
        hyp += list(t)
        hyp_final += [k] * len(t)
    pairs = align(ref, hyp)
    edits = [0] * len(lines)
    final_lines = [dict() for _ in finals]      # final → {줄: 붙은 글자 수}
    line_finals = [dict() for _ in lines]       # 줄 → {final: 맞은 글자 수}
    last_line = 0
    for r, h in pairs:
        if r is not None:
            last_line = ref_line[r]
        k = last_line
        if r is None or h is None or ref[r] != hyp[h]:
            edits[k] += 1
        if r is not None and h is not None:
            fk = hyp_final[h]
            final_lines[fk][k] = final_lines[fk].get(k, 0) + 1
            if ref[r] == hyp[h]:
                line_finals[k][fk] = line_finals[k].get(fk, 0) + 1
    # 줄에 붙은 글자가 2자 이상일 때만 그 줄에 걸친 것으로(정렬 경계에서 한두 글자 새는 것은 무시)
    spans = []
    for k, f in enumerate(finals):
        wall, text, st, en = f
        spans.append({"text": text, "start": st, "end": en, "wall": round(wall, 2),
                      "lines": [lines[i]["id"] for i, c in sorted(final_lines[k].items()) if c >= 2]})
    rows = []
    for k, l in enumerate(lines):
        mine = [fk for fk, c in line_finals[k].items() if c >= 2]
        merged = any(len(spans[fk]["lines"]) > 1 for fk in mine)
        kind = "누락" if not mine else "합쳐짐" if merged else "나뉨" if len(mine) > 1 else "정확"
        n = max(1, len(norm(l["text"])))
        row = {"id": l["id"], "ref": l["text"], "kind": kind, "finals": sorted(mine), "edits": edits[k], "chars": n,
               "hyp": " | ".join(spans[fk]["text"] for fk in sorted(mine))}
        if mine and spans[max(mine)]["end"] is not None:
            last = spans[max(mine)]
            row["delay"] = round(last["end"] - l["end"], 2)          # 말 끝 → 끝점을 알아챔(소리 시간)
            if a.realtime:
                row["compute"] = round(last["wall"] - last["end"], 2)
        rows.append(row)
    te, tn = sum(r["edits"] for r in rows), sum(r["chars"] for r in rows)
    counts = {k: sum(1 for r in rows if r["kind"] == k) for k in ("정확", "나뉨", "합쳐짐", "누락")}
    # 지연은 그 줄로 끝나는 final만(합쳐진 final은 뒤 줄 기준)
    delays = sorted(r["delay"] for r in rows if "delay" in r and spans[max(r["finals"])]["lines"][-1:] == [r["id"]])
    out = {"lines": rows, "finals": spans, "counts": counts, "edits": te, "chars": tn, "seconds": round(secs, 2),
           "delay_median": delays[len(delays) // 2] if delays else None, "delay_max": delays[-1] if delays else None}
    comp = sorted(r["compute"] for r in rows if "compute" in r)
    if comp:
        out["compute_median"] = comp[len(comp) // 2]
    if SECOND:
        rev = list(LAST_REVISE)
        d = sorted(x["delay"] for x in rev)
        out["revised"] = rev
        print(f"  {name:13} 2단계({SECOND}) 바꿈 {len(rev)}/{len(finals)}" + (f"  final → 바뀐 글 중앙 {d[len(d) // 2]}s 최대 {d[-1]}s" if d and a.realtime else ""), flush=True)
    print(f"  {name:13} final {len(finals)}개 / 줄 {len(lines)}  {counts}  CER {te}/{tn} = {te / max(1, tn):.1%}"
          f"  확정 지연 중앙 {out['delay_median']}s 최대 {out['delay_max']}s" + (f"  계산 지연 중앙 {out['compute_median']}s" if comp else ""), flush=True)
    if a.verbose:
        for r in rows:
            print(f"    {r['id']:6} {r['kind']:4} {r['edits']}/{r['chars']}  {r['hyp']}", flush=True)
    return out


# ───────────────────────── 자막 만들기(transcribe) ─────────────────────────

ASR = {
    "zipformer-ko": (["ko-streaming-encoder.int8.onnx", "ko-streaming-decoder.onnx", "ko-streaming-joiner.int8.onnx"], "ko-streaming-tokens.txt"),
    "whisper": (["whisper-small-encoder.int8.onnx", "whisper-small-decoder.int8.onnx"], "whisper-small-tokens.txt"),
    "sensevoice": (["sense-voice.int8.onnx"], "sense-voice-tokens.txt"),
}


def transcribe(a, kind, wav, speakers):
    models, tokens = ASR[kind]
    out = os.path.join(a.out, f"transcribe-{kind}-{os.path.splitext(os.path.basename(wav))[0]}.json")
    args = [a.worker, "transcribe", "--wav", wav, "--out", out,
            "--seg", os.path.join(a.models, "segmentation.onnx"), "--emb", os.path.join(a.models, "speaker-campplus.onnx"),
            "--asr", kind, "--asr-model", ";".join(os.path.join(a.models, m) for m in models),
            "--tokens", os.path.join(a.models, tokens), "--lang", "ko", "--speakers", str(speakers)]
    start = time.time()
    r = subprocess.run(args, capture_output=True)
    secs = time.time() - start
    if r.returncode != 0:
        raise RuntimeError(kind + ": " + r.stderr.decode("utf-8", "replace"))
    with open(out, encoding="utf-8") as f:
        return json.load(f)["lines"], secs


def assign(ref_lines, hyp_lines):
    """자막 줄마다 겹침이 가장 큰 정답 줄에 붙인다 → 정답 줄별 (글, 화자 목록)."""
    got = {l["id"]: {"text": [], "speakers": []} for l in ref_lines}
    for h in hyp_lines:
        best, overlap = None, 0.0
        for r in ref_lines:
            o = min(r["end"], h["end"]) - max(r["start"], h["start"])
            if o > overlap:
                best, overlap = r, o
        if best is not None:
            got[best["id"]]["text"].append(h["text"])
            got[best["id"]]["speakers"].append(h["speaker"])
    return got


def eval_transcribe(a, manifest, kind):
    res = {}
    for name, speakers in (("solo.wav", 1), ("dialogue.wav", 0)):
        ref_lines = manifest["files"][name]
        hyp_lines, secs = transcribe(a, kind, os.path.join(a.audio, name), speakers)
        got = assign(ref_lines, hyp_lines)
        rows, te, tn = [], 0, 0
        for r in ref_lines:
            hyp = " ".join(got[r["id"]]["text"])
            e, n = cer(r["text"], hyp)
            te += e
            tn += n
            rows.append({"id": r["id"], "speaker": r.get("speaker"), "ref": r["text"], "hyp": hyp, "edits": e, "chars": n,
                         "hyp_speakers": got[r["id"]]["speakers"]})
        item = {"seconds": round(secs, 2), "edits": te, "chars": tn, "lines": rows, "detected_speakers": sorted({h["speaker"] for h in hyp_lines})}
        if name == "dialogue.wav":
            # 화자 일치율: 정답 화자(A/B)마다 가장 많이 붙은 라벨을 그 사람으로 보고, 맞게 붙은 줄 비율
            votes = {}
            for row in rows:
                for s in row["hyp_speakers"]:
                    votes.setdefault(row["speaker"], {}).setdefault(s, 0)
                    votes[row["speaker"]][s] += 1
            # 라벨 하나는 한 사람에게만(표가 많은 짝부터) — 한 명으로 묶였으면 다른 사람 줄은 틀린 것으로 센다
            pairs = sorted(((n, spk, lab) for spk, v in votes.items() for lab, n in v.items()), reverse=True)
            label, used = {}, set()
            for n, spk, lab in pairs:
                if spk not in label and lab not in used:
                    label[spk] = lab
                    used.add(lab)
            ok = sum(1 for row in rows if row["hyp_speakers"] and all(s == label.get(row["speaker"]) for s in row["hyp_speakers"]))
            item["speaker_accuracy"] = f"{ok}/{len(rows)}"
            item["speaker_map"] = label
        res[name] = item
        print(f"  {kind:12} {name:13} CER {te}/{tn} = {te / max(1, tn):.1%}  {secs:.1f}s  화자 {item['detected_speakers']} {item.get('speaker_accuracy', '')}", flush=True)
    return res


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--worker", required=True)
    ap.add_argument("--models", required=True)
    ap.add_argument("--audio", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--realtime", action="store_true")
    ap.add_argument("--with-lines", action="store_true", help="줄 WAV마다 따로 listen(인식 자체 CER)")
    ap.add_argument("--with-transcribe", action="store_true", help="자막 만들기(긴 녹음 한 번에) 시험도")
    ap.add_argument("--end-silence", default=None, help="이 PC 실시간 끝점 쉼(초) — 실험용")
    ap.add_argument("--verbose", action="store_true", help="줄마다 결과 출력")
    ap.add_argument("--second", choices=["whisper", "sensevoice"], help="이 PC 실시간 2단계 모델")
    a = ap.parse_args()
    global END_SILENCE, SECOND
    END_SILENCE = a.end_silence
    SECOND = a.second
    os.makedirs(a.out, exist_ok=True)
    with open(os.path.join(a.audio, "manifest.json"), encoding="utf-8") as f:
        manifest = json.load(f)
    results = {"tts": manifest.get("tts"), "end_silence": END_SILENCE, "realtime": a.realtime, "second": SECOND}
    print("[이 PC 실시간] 이어서 넣고 문장 분리" + (" (실제 속도)" if a.realtime else ""), flush=True)
    for name in manifest["files"]:
        results["split_" + name] = split(a, manifest, name)
    if a.with_lines:
        print("[이 PC 실시간] 줄마다 따로", flush=True)
        results["stream_lines"] = stream_lines(a, manifest)
    if a.with_transcribe:
        for kind in ASR:
            print(f"[자막 만들기] {kind}", flush=True)
            results["transcribe_" + kind] = eval_transcribe(a, manifest, kind)
    with open(os.path.join(a.out, "results.json"), "w", encoding="utf-8") as f:
        json.dump(results, f, ensure_ascii=False, indent=1)
    print("결과: " + os.path.join(a.out, "results.json"))


if __name__ == "__main__":
    sys.exit(main())
