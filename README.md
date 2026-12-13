# Folderss Voice

[Folderss](https://github.com/zaruous/Folderss) 파일 관리자용 녹음기 플러그인입니다.
[Folderss 플러그인 템플릿](https://github.com/zaruous/FolderssPLuginTemplate)에서 시작했습니다. 등록·화면 시험·릴리스 방법은 템플릿 README와 같습니다.

설계와 단계 계획: [`docs/design.md`](docs/design.md) · 화면 미리보기(브라우저): [`docs/ui-poc.html`](docs/ui-poc.html)

## 기능

| 기능 | 내용 |
|---|---|
| 장치 | Windows 녹음 장치 선택(기본 장치는 Windows 설정을 따라감), ↻ 새로 고침 |
| 모니터링 | 녹음하지 않을 때도 레벨 미터와 주파수 보기. **화면이 보일 때만** 마이크를 연다. 끄면 마이크를 닫는다 |
| 시각화 | 스펙트로그램(시간×주파수, 약 10초), 스펙트럼, 파형. 세로축 50 Hz~8 kHz 로그 |
| 레벨·게인 | 피크 미터, 피크 유지, 클리핑(CLIP) 표시. 녹음 게인 0~+24 dB(녹음 파일에만 적용 — Windows 마이크 볼륨은 바꾸지 않음) |
| 녹음 | 녹음 / 일시정지·재개 / 중지. 16-bit PCM 모노 WAV, 장치 샘플레이트. 일시정지 구간은 파일에 들어가지 않음 |
| 녹음 파일(오른쪽) | 최근 것부터, 길이·크기 표시. 재생·위치 이동, 이름 변경, 휴지통으로 삭제, 탐색기에서 보기, 폴더 바꾸기 |
| 복구 | 1초마다 헤더를 갱신해, Folderss가 비정상 종료돼도 그때까지 녹음이 남는다. 그런 파일은 "복구 필요"로 표시되고 `복구`로 고친다 |

단축키(플러그인 화면 안): `Space` 녹음·일시정지, `Ctrl+.` 중지. 기본 저장 폴더: `내 음악\Folderss Recordings`.

**주의**: 창(또는 퍼스펙티브)을 닫으면 녹음을 저장하고 멈춥니다. 퍼스펙티브에서 다른 화면으로 전환만 하면 녹음은 계속됩니다.

### 화자 구분 자막 (2단계)

| 기능 | 내용 |
|---|---|
| 자막 만들기 | 고른 녹음을 **이 PC에서** 화자를 나누고 받아쓴다(음성을 밖으로 보내지 않음). 화자 수는 자동 또는 직접 지정 |
| 모델 | 처음 한 번 [받기]를 눌러 내려받는다(약 390MB, huggingface.co, SHA-256 확인). 인터넷이 막혀 있으면 모델 폴더에 직접 넣을 수 있다. 인식 모델은 Whisper small(기본), SenseVoice, **한국어 스트리밍 Zipformer**(한국어 전용, 142MB — 실시간 자막 '이 PC' 엔진과 같은 파일) 중에서 고른다 |
| 화자 이름 | 화자 칸에서 이름을 바꾸면 그 화자의 모든 줄에 반영. 같은 이름이 둘이면 합치기 |
| 줄 고치기 | 줄마다 화자·글 수정, 시각을 누르면 그 위치부터 재생, 재생 중인 줄 강조 |
| 화자 잘라내기 | 그 화자가 말한 구간만 이어 붙인 WAV(`원본_이름.wav`). 겹쳐 말한 구간은 기본 제외 |
| SRT 내보내기 | 녹음 옆 `.srt` |
| 외부 인식 서버 | (선택) OpenAI 호환 서버(`/v1/audio/transcriptions`)에 받아쓰기를 맡긴다. Folderss 설정 > 녹음기에서 주소를 넣고 **전송을 허용**해야 선택 항목에 나타나고, 그 항목을 골라 실행할 때만 보낸다. 화자 나누기는 이 PC에서 하고 줄마다 잘라낸 소리만 보낸다 |

### 실시간 자막

| 항목 | 내용 |
|---|---|
| 화면 | 음성 관리자에는 **실시간 자막 스위치**(와 지우기·복사)만 있다. 엔진·보정·모델 받기·연결 테스트는 **설정 > 녹음기 > 실시간 자막**. 저장하면 켜져 있는 자막이 약 2초 안에 새 설정으로 다시 시작한다 |
| 엔진 | 설정에서 고른다. **이 PC: 한국어 스트리밍**(기본, sherpa-onnx Zipformer — 소리를 밖으로 보내지 않아 허용 불필요, 처음에 [모델 받기]로 약 142MB), **서버**(아래), **Windows 음성 인식**(설정 > 녹음기에서 허용 시, Microsoft 온라인 음성 인식 — Windows 음성 인식 팩에는 한국어가 없다) |
| 이 PC 엔진 | 모니터링 마이크 소리를 그대로 작업 프로세스(`worker\FolderssVoice.Worker.exe listen`)에 넘긴다. 말하는 중 글이 맨 끝에 기울임체로 먼저 보이고, 0.5초 쉬면 확정된다(문장 끝·쉼표에서 끊김). 다른 창으로 포커스가 옮겨가도 끊기지 않는다(Win+H와 다름). 마이크 소리가 작으면 자동으로 최대 20dB까지 키운다 |
| 보정(이 PC, 2단계) | 설정에서 고른다 — 보정 없음 / **Whisper small(기본)** / SenseVoice(라이선스 확인 필요). 말이 끝나면 그 소리를 이 모델로 다시 받아써 약 1초 뒤 글을 바꾼다(TTS 시험 글자 오류 18% → 10%). 모델은 자막 만들기와 같은 것 — 없으면 설정의 [모델 받기]가 함께 받고, 받기 전에는 보정 없이 받아쓴다. 밀리면 그 말은 건너뛴다(1단계 글 유지) |
| 테스트 | 설정의 [테스트] — 마이크는 쓰지 않는다. 이 PC: 작업 프로세스로 모델(·보정 모델)을 올려 보고 걸린 시간 / 서버: 무음 1초를 보내 응답 확인(전송 허용 필요) / Windows: 설치된 받아쓰기 언어 확인 |
| 동작(서버) | 모니터링 중 마이크 소리를 말 구간(쉼 0.8초 기준, 최대 12초)으로 끊어 외부 인식 서버로 보내고, 돌아온 글을 화면 아래에 차례대로 붙인다. 3초보다 짧은 말은 2.5초 안에 이어지는 다음 말과 합쳐 보낸다(짧은 조각에서 없는 말을 지어내는 것 줄이기). [지우기]·[복사] |
| 문맥(서버) | 설정 > 녹음기 **실시간 자막 문맥**: 앞에서 받아쓴 글 몇 개(0~5, 최대 300자)를 다음 요청의 `prompt`로 함께 보낸다. **기본 0(보내지 않음)** — 이어지는 대본에서는 나아졌지만 주제가 바뀌는 대화에서는 앞 글에 끌려가 오히려 나빠져서. 실시간 자막을 다시 켤 때부터 적용 |
| 서버 전송 조건 | 설정 > 녹음기에서 서버를 넣고 **전송을 허용**했을 때만 **실시간 자막** 스위치를 켤 수 있고(기본 꺼짐), 스위치를 켠 상태에서 **모니터링이 실제로 듣는 동안**(화면이 보이고 모니터링 체크)만 보낸다. 모니터링 체크만으로는 보내지 않는다. 켜는 순간 보내는 곳을 상태 줄에 알린다 |
| 화자 | 구분하지 않는다. 화자는 녹음 뒤 [자막 만들기]가 붙인다 |
| 지연(서버) | 글자 단위가 아니라 **말 구간 단위**: 말이 끝나고(0.8초 쉼) 서버 응답이 올 때까지 늦게 나온다. 짧은 말은 다음 말을 최대 2.5초 기다린다. 쉬지 않고 길게 말하면 최대 12초마다 끊어 보낸다 |
| 녹음과 함께 | 녹음 중에 시작한 말은 녹음 기준 시각으로 `녹음.wav.live.txt`에 남긴다(`[00:03:21.4] 글`). `.voice.json`은 건드리지 않는다 |
| 서버가 멈추면 | 한 번 실패는 알리고 계속, 세 번 연달아 실패하면 멈추고 스위치를 끈다. 서버가 따라오지 못하면 가장 오래된 대기 구간부터 건너뛴다 |

### 받아쓰기 (탭)

화면 위쪽 `음성 관리자 | 받아쓰기`에서 고른다(항상 음성 관리자로 열림). 큰 글 칸과 **[🎤 Win+H 음성 입력]**만 있다.

| 항목 | 내용 |
|---|---|
| Win+H 음성 입력 | 글 칸 끝에 커서를 두고 Windows 음성 입력(Win+H)을 켠다. 한국어 품질이 좋다. Windows 기능이라 허용 설정 없이 쓸 수 있다(음성은 Microsoft로 감). **몇 초 조용하거나 다른 창으로 포커스가 옮겨지면 Windows가 끄므로 다시 눌러야 한다**(켜짐 여부를 알 API가 없어 자동으로 다시 켜지 않음, 켜져 있을 때 누르면 꺼짐) |
| 글 칸 | 직접 고칠 수 있고 [복사]·[저장…]·[지우기](Ctrl+Z로 되돌림). 쓰는 동안 자동 임시 저장, 다시 열면 이어짐 |
| 끊기지 않는 받아쓰기 | 음성 관리자의 **실시간 자막**(이 PC 엔진)을 쓴다 — 플러그인 받아쓰기 엔진(이 PC·서버·Windows 음성 인식)은 그쪽으로 옮겼다 |

자막 원본은 녹음 옆 `녹음.wav.voice.json`이고 고칠 때마다 저장됩니다. 인식·화자 분리는 별도 작업 프로세스(`worker\FolderssVoice.Worker.exe`, [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx))에서 돕니다.

잡음 보정(3단계), 겹친 목소리 분리(4단계)는 아직 없습니다. 겹친 목소리 분리의 현재 수준은 [실험 기록](docs/experiments/overlap-separation/README.md)에 있습니다.

## 빌드·시험

```powershell
dotnet build src/FolderssVoice                 # → src/FolderssVoice/bin/Debug/net8.0-windows/FolderssVoice.zip
dotnet test tests/FolderssVoice.Tests          # 오디오 핵심 단위 시험 (Linux에서도 실행)
pwsh scripts/ui-test.ps1                       # 화면 시험 (Windows, 숨은 데스크톱)
```

### 직접 써 보기(개발)와 추적 로그

```powershell
$env:FOLDERSS_UI_INTERACTIVE=1; dotnet test tests/FolderssVoice.UiTests --filter OpenView   # 보이는 화면에 녹음기 창(닫을 때까지)
Get-Content (Get-ChildItem $env:TEMP\folderss-uitest\FolderssVoice\run-*\plugin-data\logs\live-trace-*.log | sort LastWriteTime | select -Last 1) -Wait -Tail 30
```

- 녹음기 창 위에 시험 호스트 막대가 붙는다 — **[⚙ 녹음기 설정]**이 Folderss의 설정 > 녹음기 탭 대신 설정 창([저장]·[닫기])을 연다.
- 이 모드에서는 모델 폴더가 Folderss 본체의 것(`%LOCALAPPDATA%\Folderss\plugin-data\zaruous.folderss-voice\models`)으로 이어진다(실행마다 다시 받지 않음).
- **실시간 자막 추적 로그**: 디버거가 붙었거나 `FOLDERSS_VOICE_TRACE=1`이면(위 모드는 자동으로 켬) `<플러그인 데이터>\logs\live-trace-<시각>.log`에 남긴다 — Folderss 본체에서도 이 변수를 켜고 실행하면 같은 로그가 생긴다.
  | 분류 | 내용 |
  |---|---|
  | `engine` | 엔진 시작(샘플레이트·보정 모델·인수)·ready·멈춤·작업 프로세스 종료·오류 |
  | `queue` | 5초마다: 캡처에서 받은 조각·작업 프로세스에 쓴 조각·대기·버림, 들어온 소리 길이 |
  | `worker` | 작업 프로세스(`listen --trace 1`): 5초마다 소리 길이 대 실제 시간·말하는 중 글·보정 대기, final(번호·소리 길이·글), 보정(걸린 시간·대기·바꿈/같음/버림·건너뜀) |
  | `ui` | 화면에 붙은 줄·보정으로 바뀐 글·맨 아래 따라가기 켜짐/꺼짐 |
  소리는 남기지 않지만 받아쓴 글은 남는다(개발용).

zip을 Folderss `⋯ 메뉴 > 설정 > 플러그인 > 플러그인 찾기…`로 등록하고 `⋯ 메뉴 > 플러그인 > 녹음기`로 실행합니다.
zip에는 `NAudio.*.dll`과 `FolderssVoice.deps.json`이 함께 들어 있어야 합니다(Folderss가 의존 DLL을 `.deps.json`으로 찾음).

## 폴더 구조

| 경로 | 내용 |
|---|---|
| `src/FolderssVoice/Core/` | FFT·샘플 변환·WAV 쓰기·파일 목록/복구 (WPF·NAudio 없음 → 단위 시험 대상) |
| `src/FolderssVoice/Platform/` | WASAPI 캡처, 재생, 휴지통 (Windows 전용, NAudio) |
| `src/FolderssVoice/RecorderView.cs`, `TranscriptPanel.cs` | 화면 |
| `src/FolderssVoice.Worker/` | 인식·화자 분리 작업 프로세스 (net8.0, sherpa-onnx) |
| `src/FolderssVoice.Dictation/` | Windows 음성 인식 작업 프로세스(실시간 자막 Windows 엔진, Windows.Media.SpeechRecognition, net8.0-windows10.0.19041.0) |
| `tests/FolderssVoice.Tests/` | 단위 시험 (net8.0, `Core` 소스 링크) |
| `tests/FolderssVoice.UiTests/` | 헤드리스 화면 시험 (Windows 전용) |
| `contract/Folderss.PluginContract/` | Folderss 계약 사본 (컴파일용, zip에 넣지 않음) |
| `docs/` | 설계서, UI 미리보기 |

## 의존성

[NAudio](https://github.com/naudio/NAudio) 2.2.1 (`NAudio.Wasapi`, `NAudio.WinMM`, MIT), [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) 2.0.3 (Apache-2.0, onnxruntime MIT 포함). 모델과 라이선스는 `docs/design.md` "2단계 구현 기록 > 모델".
