# 겹친 목소리 분리 실험

한국어 음성 두 개를 겹친 뒤 공개 AI 모델과 알고리즘 방식으로 다시 나눠, 지금 어느 수준까지 되는지 본 실험이다.
플러그인 기능이 아니고, 설계 판단(겹친 구간 분리를 넣을지, 어떤 방식으로)을 위한 자료다.

## 방법

- 음성: [Zeroth-Korean](https://huggingface.co/datasets/kresnik/zeroth_korean) 시험 세트(낭독체, CC BY 4.0)에서 서로 다른 화자 5쌍, 각 7초 이내. 같은 크기(0 dB)로 처음부터 끝까지 겹침
- 조건 A: 깨끗한 겹침 / 조건 B: 계산으로 만든 방 울림(잔향 0.4초, 직접음이 잔향보다 5 dB 큼) + 잡음(20 dB 작게)
- 방법: SpeechBrain SepFormer 3종(학습 데이터 Libri2Mix·WSJ0-2mix는 8 kHz, WHAMR!는 16 kHz), 비지도 NMF(기저 40개) + 기저 군집
- 지표: SI-SDR 개선(dB, 클수록 좋음), 글자 오류율(분리한 소리를 Whisper small로 받아쓴 글 vs 겹치지 않은 원음을 받아쓴 글), 처리 시간/음성 길이. CPU 4코어

## 결과 (5쌍 평균, `results.json`에 쌍별 수치)

| 방법 | A 개선 | A 글자 오류 | B 개선 | B 글자 오류 | 처리 시간 |
|---|---|---|---|---|---|
| 겹친 그대로 | 0 dB | 84% | 0 dB | 87% | |
| SepFormer, Libri2Mix 학습 | +10.1 dB (5.4~12.7) | 27% | +5.3 dB (0.9~9.6) | 70% | 0.6× |
| SepFormer, WSJ0-2mix 학습 | +3.1 dB | 55% | +1.0 dB | 83% | 0.6× |
| SepFormer, WHAMR! 학습 | 0.0 dB | 35% | −1.7 dB | 78% | 1.3× |
| NMF + 군집 | −3.7 dB | 100% | −3.7 dB | 100% | 0.1× |
| 겹치지 않은 원음 | | 2% | | 4% | |

- 같은 구조라도 학습 데이터에 따라 +10 dB와 +3 dB로 갈린다. 논문 수치(20 dB 안팎)는 학습한 것과 같은 종류의 데이터에서 잰 값이다.
- 방 울림이 섞이면 절반으로 떨어지고 글자 오류 70% — 자막으로 쓰기 어렵다.
- 음높이가 비슷한 두 사람(약 126/125 Hz)은 +5.4 dB, 남녀 쌍은 +12.7 dB.
- WHAMR! 모델은 잡음·울림까지 지워 소리 모양이 바뀌므로 dB는 낮지만 글자 오류는 두 번째로 좋다.
- NMF는 겹친 그대로보다 나빠졌다.

## 한계

5쌍뿐이라 경향만 본다. 낭독체를 완전히 겹친 가장 어려운 조건이고(실제 대화의 겹침은 더 짧고 한쪽이 작음), 방 울림은 실제 녹음이 아니다. 세 명 이상 겹침은 보지 않았다.

## 제품에 주는 의미

- 겹친 구간 분리는 "되살리기 시도"로 둔다 — 원본과 나란히 들어 보고 사용자가 채택. 자동으로 자막에 반영하지 않는다.
- 실제 회의 녹음(화자별 정답이 있는 것)으로 다시 재야 한다.

## 다시 돌리기

```bash
python -m venv .venv && . .venv/bin/activate
pip install --index-url https://download.pytorch.org/whl/cpu torch torchaudio
pip install speechbrain soundfile scikit-learn huggingface_hub pyarrow pandas faster-whisper jiwer
python -c "from huggingface_hub import hf_hub_download as d; print(d('kresnik/zeroth_korean','data/test-00000-of-00001.parquet',repo_type='dataset',local_dir='data'))"
python run.py data/data/test-00000-of-00001.parquet     # out/ 에 음성과 results.json
```

Python 3.13, torch 2.15(CPU), speechbrain 1.1.2에서 돌렸다. 모델은 처음 실행 때 Hugging Face에서 받는다(약 수백 MB). 다른 음성으로 보려면 `run.py`의 `items` 만드는 부분을 바꾼다.
