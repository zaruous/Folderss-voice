# UX 디자인 리뷰 — Codex

- 날짜: 2026-12-13
- 대상: 커밋 `f9ac103`의 녹음기 화면과 설정 > 녹음기
- 실행: `codex exec -s danger-full-access -i <캡처 6장> -`
  - 프롬프트로 읽기만 하라고 지시했고, 끝난 뒤 `git status`로 바뀐 파일이 없음을 확인했다.
  - 읽기 전용 샌드박스로 돌린 첫 실행은 Windows 샌드박스 준비 도우미가 권한 창에서 취소되어(오류 1223) 명령을 실행하지 못했다. 그래서 샌드박스 없이 다시 돌렸다.
- 넘긴 캡처는 UI 시험이 숨은 데스크톱에서 찍은 것이다(`%TEMP%\folderss-uitest\FolderssVoice\run-20261213-135556`, `-135619`).
  - mic-health, file-rename, live-caption-local, settings-Black, settings-Light, theme-Light
- 사용자 가정: 회의를 녹음하고 자막을 보는 사내 사용자(음향 비전문가).

## 요약

**6 / 10** — 녹음부터 화자별 자막 편집까지 한곳에서 할 수 있다. 하지만 회의 중 가장 자주 볼 녹음 상태와 자막이 음향 진단보다 뒤에 있다. 또 실시간 자막이 멈췄을 때 바로 이어갈 방법이 잘 보이지 않는다.

### 문제점(심각한 순서)

| # | 위치 | 문제 → 방향 |
|---|---|---|
| 1 | 자막 만들기, 실시간 자막 상태 줄 | 음성이 이 PC에서 처리되는지 외부 서버로 가는지 실행 직전에 알기 어렵다 → 버튼 옆에 "이 PC에서 처리" / "○○ 서버로 음성 전송" 표시 |
| 2 | Space 안내, 체크박스·버튼 | 체크박스·버튼에서 Space를 누르면 녹음이 시작되거나 일시정지된다 → 포커스된 컨트롤의 기본 동작을 우선 |
| 3 | 실시간 자막 + 모니터링 | 체크되어 있는데 자막이 안 나올 때 다음 행동을 찾아야 한다 → 사유 옆에 [마이크 듣기 켜기]·[자막 설정 열기] |
| 4 | 왼쪽 녹음 제어·하단 자막 | 큰 그래프 때문에 녹음 상태·타이머·자막이 아래로 밀리고 잘린다(파일명 `fi…`) → 상태·타이머를 위로, 자막 최소 높이 확보, 그래프는 접을 수 있게 |
| 5 | 자막 탭 / 파일 목록 | 파일을 고르면 읽던 실시간 자막이 사라진다 → 선택만 바꾸고 [이 녹음의 자막 보기]로 전환 |
| 6 | 자동 맞춤, 마이크 상태 게이지 | "고음", "말/잡음", "CLIP"은 비전문가가 읽기 어렵고, 할 일은 툴팁에 숨어 있다 → 원인과 행동을 문장으로 표시하고 dB는 상세로. 자동 맞춤이 Windows 볼륨도 바꾼다고 표시 |
| 7 | 설정 > 모델 | 필수(134MB)와 선택(358MB) 모델이 똑같이 "없음 [받기]"로 보인다 → "실시간 자막에 필요" / "선택 · 보정"으로 구분하고 주 버튼은 [실시간 자막 준비] |
| 8 | 복구 필요, F2 편집, 삭제 | 복구 버튼이 행과 떨어져 있고, 이름 오류는 툴팁과 상태 줄에 흩어져 있다 → 행 가까이에 [복구]·오류 표시, 편집 중 "Enter 저장 · Esc 취소" 안내, "삭제"를 "휴지통으로"로 통일, 여러 개를 지울 때는 확인 창 첫 포커스를 취소에 |
| 9 | 단축키 안내, 목록 배지, 게이지 | 보조 정보가 작고 흐리다. 배지가 고정색이고, 측정 전에도 게이지 색 구간이 그대로 보인다 → 테마 색을 쓰고 측정 전에는 "측정 안 함" |

### 잘된 점
- F2·Enter·Del로 파일을 다루는 방식이 익숙하고, 이름을 바꾸면 자막 파일도 따라간다.
- 자막 줄의 시각을 누르면 그 위치부터 재생되고, 재생 중인 줄이 강조된다.
- 목록에 "복구 필요"가 글자로 붙어 있어 비정상 종료된 녹음을 알아볼 수 있다.

### 먼저 고칠 3개(Codex 의견)
1. Space 처리 범위 좁히기 — 키 처리 한 곳과 안내 문구만 고치면 된다.
2. 자막을 실행하는 곳에 처리 대상(이 PC / 전송 서버) 표시.
3. 실시간 자막이 멈춘 사유 옆에 해결 버튼(마이크 듣기 켜기, 설정 열기).

## 사실 확인(Claude가 코드에서 직접 확인)

| Codex 주장 | 확인 |
|---|---|
| 체크박스·버튼에서 Space를 누르면 녹음이 시작되거나 일시정지됨 | **맞음(버그)** — `RecorderView.OnPreviewKeyDown`(`RecorderView.cs:1130`)은 TextBox·ComboBox·자막 패널만 예외로 둔다. CheckBox·Button·ListBox에 포커스가 있어도 Space를 가로챈다 |
| 녹음 중이라도 모니터링이 꺼져 있으면 실시간 자막이 멈춤 | 맞음 — `_livePanel.Update(_vizActive && …)`(`RecorderView.cs:922`)이고, `_vizActive`는 모니터링이 켜져 있어야 참 |
| 파일을 고르면 자막 탭이 녹음 파일로 바뀜 | 맞음 — `OnFileSelected`에서 `_fileTab.IsChecked = true`. 직전에 요청받아 넣은 동작이지만, Codex는 회의 중 실시간 자막을 놓치게 된다고 지적한다 |
| 여러 개 삭제할 때도 확인 창 첫 포커스가 확인 버튼 | 맞음 — `ConfirmDialog`는 항상 확인 버튼에 포커스(휴지통이라 되살릴 수 있다는 판단) |

## 응답 원문

**6/10.** 녹음부터 화자별 자막 편집까지 한곳에서 할 수 있지만, 회의 중 가장 자주 확인할 녹음 상태와 자막이 음향 진단보다 뒤에 있고, 실시간 자막이 멈췄을 때 바로 이어갈 방법이 잘 보이지 않습니다.

첨부 캡처와 현재 소스를 읽어 검토했습니다. 파일은 수정하지 않았습니다. 키보드 충돌은 소스의 이벤트 처리에 근거한 판단이며, 실제 키 입력·스크린 리더·고대비 모드는 시험하지 않았습니다.

## 문제점과 개선 방향

심각한 순서입니다.

| 순위 | 화면과 위치 | 문제와 개선 방향 |
|---|---|---|
| 1 | `file-rename.png` · 하단 **녹음 파일 → 자막 만들기**, `live-caption-local.png` · **실시간 자막** 상태 줄 | **회의 음성이 어디서 처리되는지 실행 직전에 확인하기 어렵습니다.** 파일 자막의 빈 상태 안내와 버튼 툴팁은 이 PC에서 처리한다고 설명하지만, 설정에서 허용하면 같은 버튼으로 외부 서버 처리도 실행할 수 있습니다. 실시간 자막은 전송 대상을 상태 줄에 표시하지만 좁으면 말줄임됩니다. 버튼 옆에 현재 선택에 맞춰 `이 PC에서 처리` 또는 `○○ 서버로 음성 전송`을 표시하고, 서버 이름은 줄바꿈해서라도 보여주세요. [TranscriptPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs:101) · [LiveCaptionPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/LiveCaptionPanel.cs:318) |
| 2 | `mic-health.png` · 녹음 버튼 아래 **Space** 안내, `live-caption-local.png` · **실시간 자막** 체크박스 | **키보드로 체크박스나 버튼을 조작하려다 녹음을 시작하거나 일시정지할 수 있습니다.** 소스에서 상위 `PreviewKeyDown`이 일부 입력 컨트롤만 예외로 두고 Space를 먼저 처리합니다. 체크박스·버튼 등 포커스된 컨트롤에 기본 키 동작을 맡기고, 녹음용 Space는 전용 영역에 한정하세요. 안내 문구에도 동작 범위를 반영하세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1130) |
| 3 | `live-caption-local.png` · **실시간 자막** 체크박스, 상단 **모니터링** | **체크되어 있는데 자막이 안 나오는 상태에서 사용자가 다음 행동을 찾아야 합니다.** 캡처는 모니터링이 꺼진 상태인데, 메시지는 화면이 가려졌을 가능성까지 함께 말합니다. 소스상 녹음 중에도 모니터링이 꺼져 있으면 실시간 자막은 멈춥니다. `마이크 듣기 꺼짐` 옆에 `[마이크 듣기 켜기]`를, 필수 모델이 없을 때는 `[자막 설정 열기]`를 보여주세요. 외부 엔진을 선택했다면 듣기를 켜는 동작 옆에 전송 대상도 표시하세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:896) · [LiveCaptionPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/LiveCaptionPanel.cs:318) |
| 4 | `mic-health.png`, `file-rename.png`, `theme-Light.png` · 왼쪽 **녹음 제어**와 하단 **자막** | **회의 중 볼 정보가 화면 아래로 밀립니다.** 큰 그래프 아래에 녹음 상태와 타이머가 있고, 캡처 크기에서 자막 안내가 세로로 잘립니다. 파일 선택 후에는 자막 대상 이름도 `fi…`로 줄어듭니다. 상단에 `녹음 중 / 일시정지 / 저장됨`과 타이머를 모으고, 자막 본문에 최소 높이를 확보하세요. 대상 파일명은 버튼과 독립된 줄에 두고, 주파수 그래프는 펼쳐 볼 수 있게 하세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:146) · [TranscriptPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs:80) |
| 5 | `live-caption-local.png` · 하단 **실시간 / 녹음 파일**, 오른쪽 녹음 목록 | **파일 하나를 고르면 읽던 실시간 자막이 화면에서 사라집니다.** 소스에서 파일 선택은 자막 탭 전환까지 일으킵니다. 회의 중 이전 녹음의 이름이나 길이를 확인하는 행동도 현재 자막에서 시선을 떼게 합니다. 파일 선택은 선택 상태만 바꾸고, `[이 녹음의 자막 보기]`로 탭을 전환하세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1516) |
| 6 | `mic-health.png`, `theme-Light.png` · **자동 맞춤**, **마이크 상태** 게이지 | **측정값은 많은데 무엇을 하면 되는지는 툴팁에 숨어 있습니다.** `고음`, `말/잡음`, `CLIP`은 회의 사용자가 바로 해석하기 어렵고, 두 볼륨 조절 중 어느 쪽이 다른 앱에도 영향을 주는지도 작은 `Windows 설정` 문구에 의존합니다. 상태 줄에 `말소리가 작습니다. 마이크에 조금 더 가까이 말해 보세요`처럼 원인과 행동을 함께 보여주세요. `자동 맞춤` 옆에는 Windows 입력 볼륨도 바뀔 수 있음을 짧게 표시하고, 주파수와 dB는 상세에 두세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:241) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:795) |
| 7 | `settings-Black.png`, `settings-Light.png` · **받아쓰기 모델**, **보정 모델**, **필요한 모델 모두 받기** | **첫 회의 전에 최소한 무엇을 받아야 하는지 훑어보기 어렵습니다.** 필수 모델 134MB와 선택 보정 358MB가 모두 `없음`과 `[받기]`로 표시되고, 하단에는 파일명이 길게 나열됩니다. `실시간 자막에 필요 · 134MB`와 `선택 · 인식 결과 보정 · 358MB`로 구분하고, 주 버튼을 `[실시간 자막 준비]`로 두세요. 모델 파일명은 설치 문제를 해결할 때 펼쳐 볼 수 있으면 충분합니다. [ApiSettings.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/ApiSettings.cs:191) |
| 8 | `mic-health.png`, `file-rename.png` · 오른쪽 **복구 필요**, 이름 편집 칸, 하단 **삭제** | **파일에서 일어난 일과 다음 동작이 떨어져 있습니다.** `복구 필요`는 행에 있지만 복구 버튼은 해당 파일을 선택한 뒤 하단에 나타납니다. F2 편집은 포커스를 옮겨도 저장되고, 오류 설명은 편집 칸의 툴팁과 왼쪽 상태 줄에 나뉩니다. 행 가까이에 `[복구]`와 이름 오류를 표시하고, 편집 중 `Enter 저장 · Esc 취소 · 다른 곳을 누르면 저장`을 보여주세요. `삭제`는 실제 동작에 맞춰 `휴지통으로`로 통일하고, 여러 파일을 옮길 때는 확인 창의 첫 포커스를 `취소`에 두세요. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1557) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1770) · [ConfirmDialog.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/ConfirmDialog.cs:38) |
| 9 | `theme-Light.png` · 왼쪽 하단 단축키와 오른쪽 **자막** 배지, `mic-health.png` · **마이크 상태** | **보조 정보가 작고 흐립니다.** 단축키 안내에 소스상 비활성 텍스트 색을 쓰고, 목록 배지는 테마와 무관한 고정색입니다. 측정이 꺼져 있어도 게이지의 적·녹 구간은 그대로 남아 미측정 상태를 한눈에 읽기 어렵습니다. 안내와 배지에 테마별 색을 쓰고, 측정 전에는 `측정 안 함`을 표시하세요. 포커스 표시와 아이콘 버튼의 접근성 이름은 실제 키보드와 스크린 리더로 확인할 항목입니다. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:298) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:781) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1497) |

## 잘된 점

- **파일 관리 동작이 익숙합니다.** F2로 목록 안에서 이름을 편집하고, Enter로 재생하고, Del로 휴지통에 보낼 수 있습니다. 이름을 바꿀 때 관련 자막 파일도 함께 따라갑니다. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1674) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1822)
- **자막에서 원래 발언으로 돌아가기 쉽습니다.** 자막 줄의 시각을 누르면 그 위치부터 재생하고, 재생 중인 줄을 강조합니다. 회의록에서 잘못 받아쓴 부분을 원음으로 확인하는 데 잘 맞습니다. [TranscriptPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs:306) · [TranscriptPanel.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/TranscriptPanel.cs:359)
- **장애가 난 녹음을 알아볼 수 있습니다.** 목록에 `복구 필요`를 글자로 붙이고, 선택한 파일에서 복구를 실행할 수 있습니다. 회의 중 앱이 종료된 뒤 어떤 파일부터 확인해야 하는지 단서가 됩니다. [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1457) · [RecorderView.cs](/D:/git/cshap/Folderss-voice/src/FolderssVoice/RecorderView.cs:1896)

## 가장 먼저 고칠 3개

1. **Space 처리 범위를 좁히기.** 한 곳의 키 처리와 안내 문구를 고쳐 의도치 않은 녹음 시작·일시정지를 막을 수 있습니다.
2. **자막 실행 위치에 처리 대상 표시하기.** 현재 선택된 엔진 정보로 `이 PC에서 처리` 또는 전송 대상을 표시하면, 사내 회의에서 음성을 보내기 전에 판단할 수 있습니다.
3. **실시간 자막의 중단 사유 옆에 해결 버튼 붙이기.** 모니터링이 꺼졌을 때는 켜기, 모델이 없을 때는 설정 열기를 제공하세요. 화면 전체를 재배치하기 전에 첫 회의에서 자막이 나오지 않는 문제부터 줄일 수 있습니다.
## 질문

```text
Windows WPF 파일 관리자(Folderss)의 플러그인 "녹음기"(FolderssVoice)의 UX 디자인 리뷰를 해 줘. 파일은 고치지 말고 읽기만 해. 답은 한국어.

첨부 이미지(실제 화면 캡처, 시험용 폴더라 녹음 목록이 짧음):
- mic-health.png: 녹음기 메인 화면(장치·마이크 볼륨·녹음 게인·[자동 맞춤], 스펙트로그램/스펙트럼/파형 합친 시각화, 마이크 상태 판정 배지 + 게이지 4개, 녹음 제어, 자막 섹션 [실시간 | 녹음 파일], 오른쪽 녹음 파일 목록·재생·버튼)
- file-rename.png: 파일 목록에서 F2로 이름을 줄 안에서 고치는 중
- live-caption-local.png: 실시간 자막 탭
- settings-Black.png / settings-Light.png: 설정 > 녹음기(엔진·받아쓰기 모델·보정 모델, 모델별 [받기] 등)
- theme-Light.png: 밝은 테마의 메인 화면
코드: src/FolderssVoice/RecorderView.cs, TranscriptPanel.cs, LiveCaptionPanel.cs, ApiSettings.cs, ConfirmDialog.cs. 기능 설명은 README.md.

사용자: 회의를 녹음하고 실시간 자막·화자별 자막을 보는 사내 사용자(음향 전문가 아님).

답할 것:
1. 한 줄 총평과 10점 만점 점수.
2. 문제점을 심각한 순서로(최대 10개): 화면 어디(캡처 이름 + 위치/컨트롤 이름), 무엇이 왜 문제인지(정보 위계, 시선 흐름, 밀도, 용어가 비전문가에게 어려운지, 상태 피드백, 일관성, 키보드·접근성, 빈 상태, 테마 대비), 고칠 방향.
3. 잘된 점 3개 이내.
4. 가장 먼저 고칠 것 3개(효과 대비 작업량 기준).
캡처만으로 확신하기 어려운 것은 추측이라고 밝혀.
```
