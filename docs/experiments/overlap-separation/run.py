"""겹친 한국어 음성 2명 분리 실험: SepFormer(AI) 2종 vs NMF(알고리즘).
조건 A: 깨끗한 합성 혼합(0 dB, 완전 겹침) / 조건 B: 방 울림(RT60≈0.5s) + 약한 잡음(SNR 20 dB)
지표: SI-SDR 개선(dB), Whisper small 글자 오류율(CER)."""
import io, json, itertools, re, sys, time
import numpy as np, soundfile as sf, torch, torchaudio
import pyarrow.parquet as pq
from sklearn.decomposition import NMF
from sklearn.cluster import KMeans

torch.set_num_threads(4)
rng = np.random.default_rng(7)
SR = 16000
DATA = sys.argv[1] if len(sys.argv) > 1 else "data/data/test-00000-of-00001.parquet"   # Zeroth-Korean 시험 세트 parquet
MAXLEN = 7 * SR

def si_sdr(est, ref):
    est = est - est.mean(); ref = ref - ref.mean()
    a = np.dot(est, ref) / (np.dot(ref, ref) + 1e-9)
    t = a * ref
    return 10 * np.log10((np.dot(t, t) + 1e-9) / (np.dot(est - t, est - t) + 1e-9))

def best_perm(ests, refs):
    best = None
    for perm in itertools.permutations(range(len(refs))):
        s = [si_sdr(ests[p], refs[i]) for i, p in enumerate(perm)]
        if best is None or sum(s) > sum(best[1]):
            best = (perm, s)
    return best

def norm(x):
    return x / (np.abs(x).max() + 1e-9) * 0.9

def rir(rt60=0.4, sr=SR):
    n = int(rt60 * sr)
    t = np.arange(n) / sr
    h = rng.standard_normal(n) * np.exp(-6.9 * t / rt60)
    h[: int(0.002 * sr)] = 0
    h[0] = 0
    h = h / np.sqrt(np.sum(h**2)) * 10 ** (-5 / 20)   # 직접음 대 잔향 비 +5 dB (마이크에서 1m 안팎)
    h[0] = 1.0
    return h

def reverb(x):
    y = np.convolve(x, rir())[: len(x)]
    return y

# ── 데이터: 서로 다른 화자 쌍 ──
df = pq.read_table(DATA).to_pandas()
def load(row):
    x, sr = sf.read(io.BytesIO(row.audio["bytes"]), dtype="float32")
    assert sr == SR
    # 앞뒤 무음 제거(겹침을 확실히)
    e = np.abs(x) > 0.02 * np.abs(x).max()
    i = np.argmax(e); j = len(x) - np.argmax(e[::-1])
    return x[i:j]
df["dur"] = [len(r.audio["bytes"]) for r in df.itertuples()]
cands = df[(df.text.str.len() > 25) & (df.text.str.len() < 60)]
speakers = sorted(cands.speaker_id.unique())
print("화자 수", len(speakers), file=sys.stderr)
pairs = []
used = set()
for a, b in itertools.combinations(speakers, 2):
    if a in used or b in used: continue
    pairs.append((a, b)); used |= {a, b}
    if len(pairs) == 6: break
items = []
for a, b in pairs:
    ra = cands[cands.speaker_id == a].iloc[0]; rb = cands[cands.speaker_id == b].iloc[0]
    xa, xb = load(ra), load(rb)
    n = min(len(xa), len(xb), MAXLEN)
    xa, xb = xa[:n], xb[:n]
    xb = xb * (np.sqrt(np.mean(xa**2)) / np.sqrt(np.mean(xb**2)))   # 0 dB
    items.append(dict(spk=(int(a), int(b)), text=(ra.text, rb.text), src=(xa, xb)))

# ── 분리기 ──
from speechbrain.inference.separation import SepformerSeparation
m8 = SepformerSeparation.from_hparams("speechbrain/sepformer-wsj02mix", savedir="models/sepformer-wsj02mix")
mL = SepformerSeparation.from_hparams("speechbrain/sepformer-libri2mix", savedir="models/sepformer-libri2mix")
m16 = SepformerSeparation.from_hparams("speechbrain/sepformer-whamr16k", savedir="models/whamr16k")
down = torchaudio.transforms.Resample(SR, 8000); up = torchaudio.transforms.Resample(8000, SR)

def _sep8(model, mix):
    with torch.no_grad():
        o = model.separate_batch(down(torch.tensor(mix)[None]))[0]          # (T, 2) @8k
    return [up(o[:, k]).numpy()[: len(mix)] for k in range(2)]
def sep_ai8(mix): return _sep8(m8, mix)
def sep_aiL(mix): return _sep8(mL, mix)
def band8(x):   # 8 kHz 모델은 4 kHz 위를 내지 않으므로 같은 대역의 기준과 비교한다
    return up(down(torch.tensor(np.asarray(x, dtype=np.float32)))).numpy()[: len(x)]

def sep_ai16(mix):
    with torch.no_grad():
        o = m16.separate_batch(torch.tensor(mix)[None])[0]
    return [o[:, k].numpy()[: len(mix)] for k in range(2)]

def sep_nmf(mix, k=40):
    """비지도 NMF: 크기 스펙트로그램을 k개 기저로 분해 → 기저를 2묶음으로 군집 → 위너형 마스크."""
    win = torch.hann_window(1024)
    S = torch.stft(torch.tensor(mix), 1024, 256, window=win, return_complex=True)
    V = S.abs().numpy() + 1e-6
    model = NMF(k, beta_loss="kullback-leibler", solver="mu", max_iter=300, init="nndsvda", random_state=0)
    W = model.fit_transform(V); H = model.components_
    feat = np.log1p(W / (W.sum(0, keepdims=True) + 1e-9) * 100).T
    lab = KMeans(2, n_init=10, random_state=0).fit_predict(feat)
    outs = []
    for c in range(2):
        Vc = W[:, lab == c] @ H[lab == c]
        mask = Vc / (W @ H + 1e-9)
        outs.append(torch.istft(S * torch.tensor(mask, dtype=torch.float32), 1024, 256, window=win, length=len(mix)).numpy())
    return outs

METHODS = [("AI: SepFormer / Libri2Mix 학습 (8 kHz)", "aiL", sep_aiL), ("AI: SepFormer / WSJ0-2mix 학습 (8 kHz)", "ai8", sep_ai8),
           ("AI: SepFormer / WHAMR! 학습 (16 kHz, 잡음·울림)", "ai16", sep_ai16), ("알고리즘: NMF + 군집", "nmf", sep_nmf)]

# ── 인식(CER) ──
from faster_whisper import WhisperModel
from jiwer import cer
asr = WhisperModel("small", device="cpu", compute_type="int8", cpu_threads=4)
def clean(t): return re.sub(r"[^0-9A-Za-z가-힣]", "", t)
def transcribe(x):
    segs, _ = asr.transcribe(x.astype(np.float32), language="ko", beam_size=5, condition_on_previous_text=False)
    return "".join(s.text for s in segs).strip()
def cer_of(x, ref):
    hyp = transcribe(x)
    return min(2.0, cer(clean(ref), clean(hyp)) if clean(hyp) else 1.0), hyp

results = []
import os; os.makedirs("out", exist_ok=True)
for idx, it in enumerate(items):
    for cond in ("A", "B"):
        s1, s2 = it["src"]
        if cond == "B":
            s1, s2 = reverb(s1), reverb(s2)
        mix = s1 + s2
        if cond == "B":
            mix = mix + rng.standard_normal(len(mix)).astype(np.float32) * np.sqrt(np.mean(mix**2)) * 10 ** (-20 / 20)
        scale = 0.9 / np.abs(mix).max(); mix, s1, s2 = (mix * scale).astype(np.float32), s1 * scale, s2 * scale
        refs = [s1, s2]
        base = [si_sdr(mix, r) for r in refs]
        row = dict(pair=idx, cond=cond, spk=it["spk"], text=it["text"], base_sisdr=float(np.mean(base)), methods={})
        # 인식 기준선: 원음(상한), 혼합 그대로(하한)
        if "asr_ref" not in it:   # 기준 글 = 깨끗한 원음을 같은 인식기로 받아쓴 글(숫자 표기 차이 등을 없앰)
            it["asr_ref"] = tuple(transcribe(x.astype(np.float32)) for x in it["src"])
            it["text_orig"] = it["text"]; it["text"] = it["asr_ref"]
        c_src = [cer_of(r.astype(np.float32), t) for r, t in zip(refs, it["text"])]
        mix_hyp = transcribe(mix)
        c_mix = [min(2.0, cer(clean(t), clean(mix_hyp)) if clean(mix_hyp) else 1.0) for t in it["text"]]
        row["cer_source"] = float(np.mean([c[0] for c in c_src])); row["cer_mix"] = float(np.mean(c_mix)); row["mix_hyp"] = mix_hyp
        sf.write(f"out/p{idx}{cond}_mix.wav", mix, SR)
        if cond == "A":
            for k in range(2): sf.write(f"out/p{idx}_src{k}.wav", norm(refs[k]), SR)
        for name, key, fn in METHODS:
            t0 = time.time(); ests = fn(mix); dt = time.time() - t0
            r_eval = [band8(r) for r in refs] if key in ("aiL", "ai8") else refs
            perm, scores = best_perm(ests, r_eval)
            if key == "ai16" and cond == "B":   # 이 모델은 울림도 지우므로 울림 없는 원음과도 비교해 좋은 쪽을 쓴다
                dry = [d * scale for d in it["src"]]
                perm2, scores2 = best_perm(ests, dry)
                if sum(scores2) > sum(scores): perm, scores = perm2, scores2
            cers, hyps = [], []
            for i, p in enumerate(perm):
                c, h = cer_of(ests[p], it["text"][i]); cers.append(c); hyps.append(h)
                sf.write(f"out/p{idx}{cond}_{key}_{i}.wav", norm(ests[p]), SR)
            row["methods"][key] = dict(name=name, sisdr=float(np.mean(scores)), sisdri=float(np.mean(scores) - np.mean(base)),
                                       per=[float(s) for s in scores], cer=float(np.mean(cers)), hyps=hyps, sec=dt, rtf=dt / (len(mix) / SR))
            print(idx, cond, key, f"SI-SDRi {row['methods'][key]['sisdri']:.1f} CER {np.mean(cers):.2f} {dt:.1f}s", file=sys.stderr)
        results.append(row)
json.dump(results, open("out/results.json", "w"), ensure_ascii=False, indent=1)

print("\n조건 | 방법 | SI-SDR 개선(dB) 평균 [최소~최대] | CER 평균 | 처리시간/음성길이")
for cond in ("A", "B"):
    rs = [r for r in results if r["cond"] == cond]
    print(f"{cond} | 원음(상한) | - | {np.mean([r['cer_source'] for r in rs]):.2f} |")
    print(f"{cond} | 혼합 그대로 | 0 | {np.mean([r['cer_mix'] for r in rs]):.2f} |")
    for name, key, _ in METHODS:
        v = [r["methods"][key]["sisdri"] for r in rs]
        print(f"{cond} | {name} | {np.mean(v):.1f} [{min(v):.1f}~{max(v):.1f}] | {np.mean([r['methods'][key]['cer'] for r in rs]):.2f} | {np.mean([r['methods'][key]['rtf'] for r in rs]):.2f}")
