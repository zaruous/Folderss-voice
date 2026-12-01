# Folderss Voice

[Folderss](https://github.com/zaruous/Folderss) 파일 관리자용 녹음기 플러그인입니다.
[Folderss 플러그인 템플릿](https://github.com/zaruous/FolderssPLuginTemplate)에서 시작했습니다. 빌드·등록·화면 시험·릴리스 방법은 템플릿 README와 같습니다.

## 빌드

```powershell
dotnet build src/FolderssVoice
```

결과: `src/FolderssVoice/bin/Debug/net8.0-windows/FolderssVoice.zip` → Folderss `⋯ 메뉴 > 설정 > 플러그인 > 플러그인 찾기…`로 등록

## 폴더 구조

| 경로 | 내용 |
|---|---|
| `src/FolderssVoice/` | 플러그인 코드, `plugin.json` |
| `tests/FolderssVoice.UiTests/` | 헤드리스 화면 시험(Windows 전용, `pwsh scripts/ui-test.ps1`) |
| `contract/Folderss.PluginContract/` | Folderss 계약 사본(컴파일용, zip에 넣지 않음) |
