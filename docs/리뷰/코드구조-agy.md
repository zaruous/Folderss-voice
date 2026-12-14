# 코드 구조 리뷰 — agy

- 날짜: 2026-12-13
- 대상: 커밋 `f9ac103` (브랜치 `feature/live-caption-local-engine`)
- 범위: `src/FolderssVoice`(UI·Core·Platform), `src/FolderssVoice.Worker`. 테스트는 참고만 함
- 실행: `agy --mode plan -p …`. 파일을 고치지 않는 plan 모드로 돌렸고, 프롬프트는 [아래](#질문)에 있다.
  - 처음 두 번은 git 같은 터미널 명령을 쓰려다 헤드리스 권한 거부로 결과 없이 끝났다.
  - 세 번째에 "파일 읽기 도구로만 읽어라"라고 지시하고, 커밋 목록과 파일 크기는 프롬프트에 직접 넣었다.
  - 이 리뷰를 맡긴 쪽(Claude)의 의견은 프롬프트에 넣지 않았다.

## 요약

| 항목 | 결과 |
|---|---|
| 스파게티 코드인가 | **부분적으로** — Core·Platform·Worker 경계는 깔끔하다. 다만 WPF UI(특히 `RecorderView.cs` 2,008줄)에 UI·상태·스레드·파일 I/O가 얽혀 있다 |
| 점수 | **6.5 / 10** (순수 로직과 프로세스 격리만 보면 8점대. UI 계층의 비대화와 중복이 점수를 깎음) |

### 좋은 점
- **도메인·플랫폼·추론 분리**
  - `MicHealth`, `AudioLevel`, `LiveCaptioner`, `SpectrumAnalyzer`는 WPF/Win32에 의존하지 않는다.
  - ONNX 추론은 별도 프로세스(Worker)에서 돌고, `JobObject.KillWithParent`로 앱과 함께 종료된다.
- **테스트 가능성**: Core가 순수 연산 위주라 마이크·UI 없이 단위 시험(`AudioLevelTests`, `MicHealthTests`)이 가능하다.
- **동시성 경계와 주석**
  - `LiveCaptioner`는 `Channel<Block>` 파이프라인을 쓰고, `MicCapture`는 예외를 격리한다.
  - `MicHealth`·`Agc`·`Plausible`에는 실측 수치를 근거로 단 주석이 있다.

### 나쁜 점
- **거대 클래스**: `RecorderView`가 다섯 가지 책임을 함께 진다.
  - UI 트리 생성
  - 캡처·녹음·재생 수명 주기
  - 픽셀 시각화
  - 볼륨·자동 맞춤
  - 파일 목록·이름 바꾸기·삭제·복구·볼륨 맞추기
- **UI와 I/O 결합**
  - `RenameFile`·`DeleteSelected`·`NormalizeSelected`가 뷰 안에서 동반 파일까지 직접 다룬다.
  - `TranscriptPanel.Run`과 `ApiSettingsPage.DownloadModels`는 `async void` 안에서 다운로드·워커·취소·UI를 함께 처리한다.
  - `LiveCaptionPanel.SaveForRecording`이 패널 안에서 `.live.txt` 쓰기와 상태를 관리한다.
- **중복**
  - `Id`·`SmallButton`·`Label`·`Setting`/`Save` 도우미가 여러 파일에 반복된다.
  - Worker `listen` 실행·`Ready`/`Error` 파싱이 `LocalLiveEngine`과 `LiveCaptionSettings.TestLocal`에 중복된다.
  - `HttpClient`가 세 곳에 흩어져 있다.
- **상태·성능**
  - 33ms 렌더 타이머(`OnTick`)가 약 2초마다 설정·모델 파일을 다시 읽는다(`RefreshAvailability`).
  - `DrawWave`가 33ms마다 `new float[WaveRing]`(24,000개)을 새로 만든다.
  - `Task.Run().ContinueWith(Dispatcher.BeginInvoke)` 같은 구식 패턴을 쓴다.
  - `LocalLiveEngine.WriteLoop`에 같은 `lastStat` 조건이 두 번 연속 나온다.
  - `WindowsLiveEngine`은 `_ = StartAsync(...)`로 결과를 기다리지 않는다.
  - (추측) `TranscriptPanel.RebuildLines`는 가상화 없이 줄마다 컨트롤을 만들어, 수천 줄이면 느려질 수 있다.
- **이름 불일치**: `ApiSettings.cs` 안에 녹음기 설정 탭 전체(`ApiSettingsPage`)가 들어 있다.

### 먼저 할 리팩토링(효과 큰 순서)

| # | 내용 | 작업량 |
|---|---|---|
| 1 | `RecorderView` 분리: 시각화 렌더러(`AudioVisualizer`, 버퍼 재사용)와 파일 목록 패널(`RecordingListPanel`)로 나누고, 동반 파일 I/O는 `Core/RecordingFiles` 서비스로 내림 | 큼 |
| 2 | UI 공통 도우미(`UiHelpers`)·설정 접근(`PluginSettings`)·`HttpClient`를 통합하고, 모델 다운로드 흐름을 `Task` 기반 `ModelDownloader`로 | 작음~중간 |
| 3 | `LocalLiveEngine`과 `TestLocal`이 함께 쓰는 Worker 실행·파싱 도우미를 만듦 | 중간 |
| 4 | `OnTick`의 2초 폴링을 저빈도 타이머나 변경 시점 갱신으로 옮기고, `ContinueWith`를 async/await + 취소로, `lastStat` 중복 조건을 하나로 | 작음 |
| 5 | `ApiSettingsPage`를 `RecorderSettingsPage.cs`로 분리하고, 자막 행을 전용 컨트롤이나 템플릿으로 | 중간 |

## 사실 확인(Claude가 코드에서 직접 확인)

| agy 주장 | 확인 |
|---|---|
| `DrawWave`가 매번 `new float[WaveRing]` | 맞음 — `RecorderView.cs:1372` |
| `OnTick`이 2초마다 `RefreshAvailability` | 맞음 — `RecorderView.cs:1189` |
| `WriteLoop`의 `lastStat` 조건이 두 번 | 맞음 — `LiveEngines.cs:304`, `:313` |
| `_ = StartAsync(...)`로 기다리지 않음 | 맞음 — `LiveEngines.cs:451` |
| `async void`로 다운로드·워커 처리 | 맞음 — `ApiSettings.cs:361`·`:417`, `TranscriptPanel.cs:408`·`:510` |
| `HttpClient` 세 곳 | 맞음 — `ApiSettings._modelHttp`, `LiveCaptionPanel._http`, `TranscriptPanel._http` |
| `Id<T>` 등 도우미가 4개 파일에 반복 | 일부 다름 — `Id<T>`는 `RecorderView`·`TranscriptPanel`·`DictationView` 3곳. 나머지 도우미(`SmallButton`·`Label`·`Setting`/`Save`)가 몇 곳에 반복되는지는 세지 않았다 |
| 동반 파일에 `.bak` 포함 | 맞음 — `.voice.json.bak` (`RecorderView.cs:1552`) |

## 응답 원문

### 1. 스파게티 코드인가?
**부분적으로 그렇다** — [Core](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core)와 [Platform](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform), [Worker](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice.Worker)의 도메인·프로세스 경계는 꽤 깔끔하지만, 이를 감싸는 WPF UI 계층(특히 [RecorderView.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs))이 2,000줄짜리 거대 클래스로 비대해져 UI·상태·스레드·파일 I/O가 한곳에 얽혀 있습니다.

---

### 2. 리팩토링 관점 점수
**6.5 / 10점**
* 순수 로직과 외부 프로세스 격리 수준만 보면 8점대이지만, UI 계층의 비대화·책임 혼재·중복 코드가 유지보수성을 깎아내립니다.

---

### 3. 판단 근거

#### 좋은 점
* **도메인·플랫폼·추론 프로세스 분리**: [MicHealth.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core/MicHealth.cs), [AudioLevel.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core/AudioLevel.cs), [LiveCaptioner.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core/LiveCaptioner.cs), [SpectrumAnalyzer.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core/SpectrumAnalyzer.cs)가 WPF/Win32 의존 없이 분리되어 있습니다. 무거운 ONNX 추론은 별도 프로세스([Program.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice.Worker/Program.cs), [Listener.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice.Worker/Listener.cs))와 [JobObject.KillWithParent](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform/TranscribeJob.cs#L150-L171)로 격리해 호스트 앱 안전성을 챙겼습니다.
* **테스트 가능성**: `Core/`가 순수 연산 위주라 [AudioLevelTests.cs](file:///D:/git/cshap/Folderss-voice/tests/FolderssVoice.Tests/AudioLevelTests.cs)나 [MicHealthTests.cs](file:///D:/git/cshap/Folderss-voice/tests/FolderssVoice.Tests/MicHealthTests.cs)처럼 마이크나 UI 없이도 핵심 판정·게인 로직을 단위 테스트할 수 있습니다.
* **동시성 경계 의식과 근거 중심 주석**: `LiveCaptioner`의 `Channel<Block>` 파이프라인([LiveCaptioner.cs:156-168](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Core/LiveCaptioner.cs#L156-L168)), `MicCapture`의 예외 격리([MicCapture.cs:86-112](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform/MicCapture.cs#L86-L112)), 그리고 `MicHealth`·`Listener.Agc`·`Listener.Refiner.Plausible`의 실측 수치/실험 근거 주석은 코드 이해도를 크게 높여 줍니다.

#### 나쁜 점
* **거대 클래스(God Class)와 책임 혼재**: [RecorderView.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs) (2,008줄) 하나가 다음 5가지 책임을 모두 집니다.
  1. 전체 WPF UI 트리 생성 (`Build`, `BuildFileActions`, `BuildHealthPanel`, `BuildCaptionSection`)
  2. 마이크 캡처·녹음·재생 수명 주기 (`OpenCapture`, `OnSamples`, `StartRecording`, `TogglePlay`)
  3. 픽셀 버퍼 시각화 렌더링 (`DrawSpectrogramColumn`, `DrawSpectrum`, `DrawWave`, `LayoutAxis`)
  4. Windows 볼륨·자동 맞춤 (`StartAutoLevel`, `FinishAutoLevel`)
  5. 파일 목록·인라인 이름 바꾸기·동반 파일 이동/삭제/복구/정규화 (`BeginRename`, `RenameFile`, `DeleteSelected`, `NormalizeSelected`)
* **UI와 파일 I/O·비동기 오케스트레이션 결합**:
  * [RecorderView.RenameFile](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L1823-L1854)과 [DeleteSelected](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L1858-L1894), [NormalizeSelected](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L595-L631)가 `.wav`와 동반 파일(`.voice.json`, `.bak`, `.srt`, `.live.txt`)의 파일 시스템 조작을 뷰 코드 안에서 직접 수행합니다.
  * [TranscriptPanel.Run](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs#L510-L567)과 [ApiSettingsPage.DownloadModels](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/ApiSettings.cs#L361-L415)가 `async void` 메서드 안에서 모델 다운로드·워커 실행·취소·UI 갱신을 한꺼번에 처리합니다.
  * [LiveCaptionPanel.SaveForRecording](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/LiveCaptionPanel.cs#L416-L436)도 UI 패널 내부에서 `.live.txt` 쓰기와 `_byRecording` 상태를 직접 관리합니다.
* **중복 코드**:
  * `Id<T>`, `SmallButton`, `Label`, `Setting`/`Save` 헬퍼가 [RecorderView.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L820-L836), [TranscriptPanel.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs#L180-L189), [LiveCaptionPanel.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/LiveCaptionPanel.cs#L148-L153), [ApiSettings.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/ApiSettings.cs#L460-L485)에 반복됩니다.
  * `FolderssVoice.Worker.exe listen` 실행 인자 조립·`Ready`/`Error`/stderr 파싱 로직이 [LocalLiveEngine](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform/LiveEngines.cs#L154-L217)과 [LiveCaptionSettings.TestLocal](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/LiveCaptionSettings.cs#L147-L241)에 중복되어 있습니다.
  * 지연 초기화된 `HttpClient` 필드가 `TranscriptPanel._http`, `LiveCaptionPanel._http`, `ApiSettingsPage._modelHttp`에 흩어져 있습니다.
* **상태·스레드·성능 처리의 거친 지점**:
  * [RecorderView.OnTick](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L1174-L1190) (33ms 렌더 타이머)에서 60틱(약 2초)마다 `_livePanel.RefreshAvailability()`를 호출해 디스크 모델 파일 확인과 설정 읽기를 폴링합니다.
  * [RecorderView.DrawWave](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L1370-L1379)는 33ms마다 `new float[WaveRing]`(24,000개)을 새로 할당합니다.
  * [MeasureSelected](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L574-L591)와 [NormalizeSelected](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs#L604-L630)는 `Task.Run(...).ContinueWith(t => Dispatcher.BeginInvoke(...))` 구식 패턴을 씁니다.
  * [LocalLiveEngine.WriteLoop](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform/LiveEngines.cs#L304-L318)에 `(DateTime.UtcNow - lastStat).TotalSeconds >= 5` 조건 블록이 연속 두 번 적혀 있어 가독성이 떨어집니다. [WindowsLiveEngine](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/Platform/LiveEngines.cs#L451) 생성자는 `_ = StartAsync(...)` fire-and-forget을 사용합니다.
  * *(추측)* [TranscriptPanel.RebuildLines](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs#L306-L356)는 `ListBox`에 `ComboBox`·`TextBox`가 든 `ListBoxItem`을 직접 다량 추가하므로, 자막 줄이 수백~수천 줄로 늘어나면 가상화 없이 초기 빌드 비용이 커질 수 있습니다.
* **파일명/이름 불일치**: [ApiSettings.cs](file:///D:/git/cshap/Folderss-voice/src/FolderssVoice/ApiSettings.cs) 안에 API 설정 모델(`ApiSettings`)뿐 아니라 실시간 자막·Windows 음성 인식 설정까지 포괄하는 전체 설정 탭 UI(`ApiSettingsPage`)가 함께 들어 있습니다.

---

### 4. 먼저 할 리팩토링 (효과 큰 순서)

1. **`RecorderView.cs` 책임 분리 (시각화 렌더러 + 파일 목록 패널/서비스 추출)** — **작업량: 큼**
   * `WriteableBitmap` 픽셀 계산·스펙트로그램·파형·주파수 축(`DrawSpectrogramColumn`, `DrawSpectrum`, `DrawWave`, `LayoutAxis`)을 별도 `AudioVisualizer` 컨트롤/렌더러로 분리하고 `DrawWave`의 `float[]` 버퍼를 재사용합니다.
   * 오른쪽 파일 목록·재생 바·인라인 이름 바꾸기(`BeginRename`)를 `RecordingListPanel`로, 동반 파일(`Companions`) 이동/삭제/정규화 I/O를 `Core/RecordingFiles` 쪽 서비스 메서드로 내립니다.

2. **UI 공통 헬퍼 및 모델 다운로드·설정 접근 통일** — **작업량: 작음~중간**
   * 4개 UI 파일에 복붙된 `Id`, `SmallButton`, `Label`, `Setting`/`Save`, `HttpClient`를 공용 유틸(`UiHelpers`, `PluginSettings`)로 통합합니다.
   * `TranscriptPanel.Run`과 `ApiSettingsPage.DownloadModels`의 모델 다운로드/취소/진행률 흐름을 `Task` 기반 공용 `ModelDownloader`로 분리해 `async void` 안의 비즈니스 흐름을 줄입니다.

3. **`LocalLiveEngine`과 `LiveCaptionSettings.TestLocal`의 워커 실행·파싱 중복 제거** — **작업량: 중간**
   * `listen` CLI 인자 조립과 `DictationMessage`(`Ready`, `Error`, `TRACE`) 파싱, 프로세스 종료 대기(`WaitForExit`/`Kill`)를 `Platform`의 공용 워커 실행 헬퍼로 통합합니다.

4. **`RecorderView.OnTick` 폴링 분리 및 구식 `ContinueWith` 정리** — **작업량: 작음**
   * 33ms 렌더 타이머(`_tick`)에서 2초 주기 설정/모델 폴링을 떼어내 별도 저빈도 타이머나 설정 변경·화면 활성화 시점 갱신으로 바꿉니다.
   * `MeasureSelected`, `NormalizeSelected`의 `Task.Run().ContinueWith(Dispatcher.BeginInvoke)`를 `async/await` + `CancellationToken`으로 정리하고, `LocalLiveEngine.WriteLoop`의 중복 `lastStat` 조건문을 하나로 합칩니다.

5. **`ApiSettings.cs` 분리 및 `TranscriptPanel` 행 UI 정리** — **작업량: 중간**
   * `ApiSettingsPage`를 `RecorderSettingsPage.cs` 같은 별도 파일로 분리해 파일명과 역할을 맞춥니다.
   * `TranscriptPanel.RebuildLines`의 코드 기반 행 생성을 전용 행 컨트롤이나 바인딩/템플릿 구조로 단순화합니다.

## 질문

```text
이 저장소(D:\git\cshap\Folderss-voice)의 C# 코드 구조를 평가해 줘.
중요: 터미널/셸 명령은 실행할 수 없는 환경이다. 명령을 쓰지 말고 파일 읽기(보기) 도구로만 파일을 열어 읽어. 파일은 절대 고치지 마.

범위: src/FolderssVoice (WPF 플러그인 UI·Core·Platform), src/FolderssVoice.Worker (sherpa-onnx 작업 프로세스). tests/ 는 참고용.
반드시 직접 읽을 파일: src/FolderssVoice/RecorderView.cs(2008줄), TranscriptPanel.cs(669줄), LiveCaptionPanel.cs(497줄), ApiSettings.cs(487줄), Core/MicHealth.cs, Core/AudioLevel.cs, Core/LiveCaptioner.cs, Platform/LiveEngines.cs, src/FolderssVoice.Worker/Listener.cs.

파일 크기(줄):
  8867 total
  2008 src/FolderssVoice/RecorderView.cs
   669 src/FolderssVoice/TranscriptPanel.cs
   530 src/FolderssVoice/Platform/LiveEngines.cs
   497 src/FolderssVoice/LiveCaptionPanel.cs
   487 src/FolderssVoice/ApiSettings.cs
   391 src/FolderssVoice.Worker/Listener.cs
   354 src/FolderssVoice/Core/LiveCaptioner.cs
   309 src/FolderssVoice/LiveCaptionSettings.cs
   299 src/FolderssVoice/Core/SpeechChunker.cs
   293 src/FolderssVoice/Core/Transcript.cs
   291 src/FolderssVoice.Worker/Program.cs
   236 src/FolderssVoice/Core/ModelCatalog.cs
   218 src/FolderssVoice/Core/MicHealth.cs
   208 src/FolderssVoice/DictationView.cs
   201 src/FolderssVoice/Core/RecordingFiles.cs
   187 src/FolderssVoice/Platform/DictationEngines.cs
   173 src/FolderssVoice/Platform/TranscribeJob.cs
   157 src/FolderssVoice/Platform/MicCapture.cs
   147 src/FolderssVoice/Core/WavAudio.cs
   125 src/FolderssVoice/Core/WavRecorder.cs
   116 src/FolderssVoice/Core/AudioLevel.cs
   115 src/FolderssVoice/Core/SpeechRecognizer.cs
   113 src/FolderssVoice/Core/SpectrumAnalyzer.cs
   104 src/FolderssVoice/Core/DictationProtocol.cs

최근 커밋:
f9ac103 녹음기: 마이크 상태·볼륨 맞추기·자막 한 섹션·파일 목록 키 조작
a45257c 문서: 실시간 자막 처리 과정 그림(HTML)
b4d645d 실시간 자막: 보정 거르기를 소리 길이 기준으로, 크기 맞춤은 말소리에서만, 시험 호스트 설정 버튼
ef199db 실시간 자막: 이 PC 한국어 스트리밍 엔진(sherpa-onnx)과 Whisper 보정, 설정으로 분리
3a635e6 Merge pull request #2 from zaruous/claude/windows-recording-plugin-mjshb1

 README.md                                          |  16 +-
 docs/design.md                                     |  10 +-
 ...52\250\353\215\270-\355\217\211\352\260\200.md" | 359 ++++++++
 ...235\264\355\224\204\353\235\274\354\235\270.md" | 391 +++++++++
 src/FolderssVoice/ApiSettings.cs                   | 159 +++-
 src/FolderssVoice/ConfirmDialog.cs                 |  64 ++
 src/FolderssVoice/Core/AudioLevel.cs               | 116 +++
 src/FolderssVoice/Core/LiveCaptioner.cs            |  43 +-
 src/FolderssVoice/Core/MicHealth.cs                | 218 +++++
 src/FolderssVoice/LiveCaptionPanel.cs              |   7 +
 src/FolderssVoice/LiveCaptionSettings.cs           |  17 +-
 src/FolderssVoice/Platform/MicVolume.cs            |  63 ++
 src/FolderssVoice/RecorderView.cs                  | 935 +++++++++++++++++----
 src/FolderssVoice/TranscriptPanel.cs               |  35 +-
 tests/FolderssVoice.Tests/AudioLevelTests.cs       |  72 ++
 .../LiveCaptionTranscriptTests.cs                  |  41 +
 tests/FolderssVoice.Tests/MicHealthTests.cs        | 122 +++
 .../FolderssVoiceHeadlessTests.cs                  | 113 +++
 18 files changed, 2574 insertions(+), 207 deletions(-)

답할 것(한국어):
1. 스파게티 코드인가? 예/아니오/부분적으로 — 한 문장 결론.
2. 리팩토링 관점 점수: 10점 만점에 몇 점.
3. 그렇게 판단한 근거 — 파일:줄 또는 메서드 이름을 들어 구체적으로. 좋은 점과 나쁜 점 모두(책임 분리, 클래스 크기, UI와 로직 결합, 상태·스레드 처리, 중복, 테스트 가능성, 이름·주석).
4. 점수를 올리려면 먼저 할 리팩토링 3~5개, 효과 큰 순서로, 각 대략 작업량(작음/중간/큼).
추측이면 추측이라고 밝혀.
```
