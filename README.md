# Coroxy

**ChatGPT와 Codex의 응답 시간, 모델, 토큰 사용량과 API 환산 비용을 한 화면에서 확인하는 로컬 모니터입니다.**

왼쪽에서 전체 대화, 프로젝트 또는 채팅을 선택하면 오른쪽에 응답 기록과 합계가 표시됩니다. Codex 응답을 더블클릭하면 해당 턴에서 발생한 모델 호출과 문맥 압축을 따로 볼 수 있습니다.

Coroxy 2.2.2는 Windows, macOS, Ubuntu에서 사용할 수 있습니다. [릴리스](https://github.com/twoeater/coroxy/releases/tag/v2.2.2)에는 [mitmproxy 12.3.2](https://github.com/mitmproxy/mitmproxy/releases/tag/v12.3.2)의 `mitmdump`가 포함됩니다. Intel Mac용 패키지에는 마지막 공식 Intel 빌드인 [12.3.1](https://github.com/mitmproxy/mitmproxy/releases/tag/v12.3.1)이 포함됩니다. 모니터링할 ChatGPT 앱이나 Codex CLI는 별도로 설치해야 합니다.

## 확인할 수 있는 정보

| 항목 | 표시 기준 |
| --- | --- |
| 응답과 개별 호출 | 시작·종료 시각, 소요 시간, 상태를 표시합니다. Codex 호출은 응답 ID가 일치할 때만 해당 대화에 연결합니다. |
| 모델과 라우팅 | 요청 모델과 응답에 표시된 모델을 비교합니다. 명시적인 라우팅 변경 이벤트와 단순한 모델명 불일치를 구분합니다. |
| 추론 강도와 Fast | 응답, 요청, 턴 설정 순으로 표시합니다. Fast 요청이 Standard로 처리된 경우도 구분합니다. |
| 토큰과 TPS | 입력·캐시·출력·추론 토큰을 표시합니다. TPS는 추론 토큰이 포함된 출력 토큰 수를 응답별 엔진 처리 시간(초)으로 나눕니다. |
| 문맥 압축 | 일반 호출과 분리해 소요 시간, 토큰 수, 비용을 집계합니다. 전체 환산 비용에는 한 번만 더합니다. |
| API 환산 비용 | [내장 단가표](windows/Stats.cs)와 관측한 사용량을 바탕으로 USD 금액을 추정합니다. 실제 청구액이나 구독 한도와는 별개입니다. |

일반 ChatGPT는 앱에 전달된 메시지와 스트리밍 이벤트를 기준으로 표시합니다. 서버가 공개하지 않은 내부 호출, 실제 라우팅 경로, 토큰 수는 확인할 수 없습니다. 앱 버전이나 인증서 정책에 따라 일부 요청이 관측되지 않을 수 있습니다.

### 숫자와 상태 읽기

- **`—`** 표시는 측정할 수 없는 값입니다. 엔진 처리 시간이 없으면 TPS를 비워 둡니다. 합산 TPS는 측정된 호출의 출력 토큰 합을 같은 호출의 엔진 시간 합으로 나눈 값입니다.
- **`≈`** 표시는 요청 모델이나 턴 설정 등으로 추정한 비용이 포함됐다는 뜻입니다. **`+`** 표시는 일부 호출을 합계에서 제외했다는 뜻입니다.
- **종료 미확인**은 종료 이벤트를 확인하지 못한 기록입니다. Codex에서 사용자 메시지만 남은 턴은 같은 세션의 후속 요청이 끝나면 진행 중 집계에서 빠집니다. 늦게 도착한 응답이나 종료 기록은 다시 반영됩니다.

## 설치 및 연결

소스에서 설치 파일을 만들려면 [빌드 및 테스트](#빌드-및-테스트)를 참고하세요. 아래 파일명은 2.2.2 기준입니다.

| 환경 | 설치 파일 | 설치 방법 |
| --- | --- | --- |
| Windows 11 x64 | `Coroxy-Setup-2.2.2-x64.exe` | 일반 사용자로 실행하고 **설치 시작**을 선택합니다. |
| macOS 14 이상 | `Coroxy-2.2.2-macOS-AppleSilicon.zip` 또는 `Coroxy-2.2.2-macOS-Intel.zip` | 칩에 맞는 ZIP을 풀고 `Coroxy.app`을 응용 프로그램 폴더에 옮깁니다. 로컬 서명 빌드로 Apple 공증은 받지 않았습니다. |
| Ubuntu Desktop | `coroxy_2.2.2-1_amd64.deb` 또는 `coroxy_2.2.2-1_arm64.deb` | `dpkg --print-architecture`로 아키텍처를 확인합니다. amd64에서는 `sudo apt install ./coroxy_2.2.2-1_amd64.deb`를 실행합니다. |

Windows x64와 WSL의 Ubuntu amd64에서 실행을 확인했습니다. macOS 두 빌드와 Ubuntu arm64는 패키지 무결성과 대상 아키텍처를 확인했으며, 실제 기기에서의 실행은 검증하지 않았습니다.

> [!IMPORTANT]
> Coroxy는 `127.0.0.1:18765`에서 정방향 프록시를 실행합니다. HTTPS 응답을 분석하려면 클라이언트가 [로컬 인증 기관(CA)](https://docs.mitmproxy.org/stable/concepts/certificates/)을 신뢰해야 합니다. 본인이 관리하거나 모니터링을 허가받은 환경에서만 사용하세요. CA 개인 키가 들어 있는 `Proxy` 폴더를 공유하지 마세요.

### Windows

1. Windows용 ChatGPT 앱을 설치한 계정에서 Coroxy를 설치합니다. 새 인증서가 필요하면 현재 사용자 신뢰 저장소에 등록하기 전에 동의를 요청합니다. 이 계정의 다른 앱에도 영향을 줄 수 있습니다.
2. **로그인 시 Windows 서비스 자동 실행**을 선택하면 관리자 동의를 거쳐 다음 로그인부터 사용자별 서비스가 실행됩니다. 설치 직후에는 사용자 수집기가 동작합니다. 모니터 창을 닫아도 수집기는 계속 실행됩니다.
3. **연결 관리**에서 프록시가 준비됐는지 확인합니다. ChatGPT를 트레이에서도 종료한 뒤 **ChatGPT via Coroxy** 바로가기로 실행합니다.
4. Codex에 계속 적용하려면 `%USERPROFILE%\.codex\.env`의 프록시 설정을 아래와 같이 맞춘 뒤 앱을 완전히 종료하고 다시 실행합니다. 기존 프록시와 예외 목록이 있다면 원래 값을 보관하고 중복 항목을 피하세요.

```dotenv
HTTP_PROXY=http://127.0.0.1:18765
HTTPS_PROXY=http://127.0.0.1:18765
ALL_PROXY=http://127.0.0.1:18765
NO_PROXY=localhost,127.0.0.1,::1
```

Windows 수집기는 설치된 ChatGPT 앱과 그 안의 Codex 실행 파일을 확인합니다. 별도로 설치한 CLI는 중계가 거부될 수 있습니다. 프록시를 중지하기 전에 `.env`에서 Coroxy용으로 변경한 항목을 원래 값으로 복원하세요.

### macOS와 Ubuntu

**연결 관리**에서 앱 실행과 로그인 자동 실행을 설정합니다. 자동 실행은 macOS의 LaunchAgent와 Ubuntu의 systemd 사용자 서비스를 사용합니다. Codex CLI에만 적용하려면 다음 명령을 사용합니다. 프록시 주소와 CA 경로는 해당 프로세스에 전달됩니다.

```sh
# macOS
/Applications/Coroxy.app/Contents/MacOS/Coroxy --codex

# Ubuntu
coroxy --codex
```

### 중계 확인과 해제

짧은 메시지를 보낸 뒤 **연결 관리**에서 최근 Codex 호출 또는 일반 대화 시각이 갱신되는지 확인하세요. 과거 로컬 기록은 프록시 연결 전에도 표시될 수 있습니다. 연결을 해제하려면 프록시 설정을 복원하고 앱을 완전히 종료한 뒤 평소 실행 경로로 다시 여세요.

## 창을 닫거나 트레이로 보내기

최소화 또는 닫기 버튼을 누르면 매번 동작을 선택할 수 있습니다. **취소**나 Esc로 원래 창에 돌아갑니다.

- **트레이로 보내기**를 선택하면 창이 숨겨집니다. macOS에서는 **메뉴 막대로 보내기**를 선택합니다. Coroxy 아이콘의 **창 열기**로 복원하거나 **모니터 종료**로 닫을 수 있습니다. Windows에서는 바로가기를 다시 실행해도 창이 열립니다.
- **일반 최소화**를 선택하면 작업 표시줄에 남습니다. macOS는 Dock으로 최소화합니다. Ubuntu에서 트레이를 지원하지 않는 데스크톱을 사용하면 트레이 옵션이 비활성화됩니다.
- 닫기에서 **모니터 종료**를 선택해도 실행 중인 수집기는 DB에 계속 기록합니다. 다음에 모니터를 열면 닫아 둔 동안의 기록도 보입니다. 개발용 `--probe` 창은 종료 시 메모리 집계가 끝나며 원본 로그는 유지됩니다.

## 데이터와 보관 기간

설치형 수집기는 중계 중인 데이터를 메모리에서 처리합니다. 통계 DB에는 대화 이름, 제공된 요약, 가명 처리한 연결 키와 사용량·상태를 저장합니다. 대화 본문, 도구 인자, 인증 헤더와 원본 응답 ID는 통계 DB에 저장하지 않습니다.

| 환경 | 로컬 데이터 폴더 |
| --- | --- |
| Windows | `%LOCALAPPDATA%\Coroxy\Data` |
| macOS | `~/Library/Application Support/Coroxy` |
| Ubuntu | `~/.local/share/coroxy` |

통계는 **현지 달력 기준 이번 달과 직전 3개월**을 보관합니다. 예를 들어 12월에는 9월 1일부터의 통계를 볼 수 있습니다. ChatGPT와 Codex 자체 기록의 보관 기간은 바꾸지 않습니다.

개발용 프로브는 설치형 수집기와 별개입니다. 본문 확인용 프로브는 콘솔에 대화 내용이 표시될 수 있습니다. 콘솔 출력, 실측 로그와 로컬 데이터 폴더를 공개 저장소에 올리지 마세요.

## 빌드 및 테스트

저장소 루트에서 실행합니다. 설치 패키지에는 실행에 필요한 프록시가 포함되며 빌드 과정에서는 별도 도구와 인터넷 연결이 필요합니다.

### Windows x64

.NET Framework 4.8의 C# 컴파일러와 PowerShell을 사용합니다. mitmproxy 12.3.2 Windows x64 배포본의 `bin` 폴더가 필요합니다. 기본 경로는 `%ProgramFiles%\mitmproxy\bin`이며 `-MitmBin`으로 바꿀 수 있습니다. 빌드는 [런타임 파일 목록](runtime-files.json)의 SHA-256과 대조합니다.

```powershell
.\build.ps1 -Package
.\test\collector.ps1
.\test\settings.ps1
.\test\tray.ps1
```

결과물은 `release\`에 생성됩니다. 추가 회귀 테스트는 Python 3과 Node.js 24 이상을 사용합니다. 로컬 실측 자료가 필요한 테스트는 해당 파일이 없으면 건너뜁니다.

```powershell
python -B -m unittest discover -s test -p '*_test.py'
.\probe.ps1 -Mode Test
```

### macOS와 Ubuntu 패키지

Linux x86-64 또는 WSL Ubuntu에서 .NET SDK 10, Python 3.14, curl, dpkg-deb, librsvg, libcairo를 사용합니다. 한 플랫폼만 빌드할 때는 `--rid linux-x64`, `linux-arm64`, `osx-arm64` 또는 `osx-x64`를 지정합니다.

```sh
python3 unix/build.py
cd release/unix
sha256sum --check SHA256SUMS
```

## 라이선스

Coroxy 자체 코드에는 [BSD Zero Clause License (0BSD)](LICENSE)를 적용합니다. 상업적 이용, 복사, 수정, 재배포가 자유롭습니다. [0BSD 조건](https://choosealicense.com/licenses/0bsd/)에 따라 Coroxy 코드에는 저작자 표시나 라이선스 사본 유지 의무가 없습니다. 소프트웨어는 보증 없이 제공됩니다.

설치 패키지에는 **mitmproxy 12.3.2**(Intel Mac은 **12.3.1**)가 포함됩니다. mitmproxy의 [MIT 라이선스](https://github.com/mitmproxy/mitmproxy/blob/v12.3.2/LICENSE)에 따라 해당 구성 요소를 재배포할 때는 원 저작권 표시와 허가문을 유지해야 합니다. 원문은 패키지의 `notices/mitmproxy.txt`와 [제3자 고지](THIRD_PARTY_NOTICES.md)에서 확인할 수 있습니다. 다른 구성 요소에도 각자의 라이선스가 적용됩니다.
