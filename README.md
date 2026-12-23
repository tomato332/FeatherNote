# FeatherNote

가볍고 빠른 로컬 마크다운 노트 앱 (Windows / WPF / .NET 8).  
불필요한 메타·임시 파일 없이 순수 폴더와 `.md` 파일만 저장한다.

## 주요 기능
- 실시간 마크다운 렌더링 (체크박스 클릭 토글, 코드 하이라이팅 + 복사, 표, 위키링크, 이미지 붙여넣기)
- 폴더 트리 및 드래그 앤 드롭 이동 (우클릭: 새 페이지 / 이름 변경 / 삭제)
- 자동 저장, 다크/라이트 모드, 창 크기·테마·마지막 페이지 기억
- QR 코드 기반 모바일 실시간 연동

## 실행 방법

### 1. 바로 실행 (Releases)
1. [Releases](https://github.com/tomato332/FeatherNote/releases)에서 `MiniNotion.exe` 다운로드
2. 더블클릭 실행 (`.NET 8 Desktop Runtime` 필요)

### 2. 직접 빌드
```powershell
dotnet run --project src/MiniNotion.csproj
```
단일 실행 파일 빌드:
```powershell
dotnet publish src/MiniNotion.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -o dist
```
