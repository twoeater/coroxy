param([switch]$Full,[switch]$Reload)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    $suffix=if($Full){'-full'}else{''}
    $check=Join-Path $PWD ".probe-tmp\body-check$suffix"
    $addon=Join-Path $check "body$suffix"
    [void][IO.Directory]::CreateDirectory($addon)
    foreach($name in 'body_view.py','forward_owner.py','forward_events.py','full_body.py','codex_events.py'){
        Copy-Item -LiteralPath (Join-Path 'probe' $name) -Destination (Join-Path $addon $name) -Force
    }
    # In this test copy only, terminate the synthetic request locally without dialing upstream.
    $fixture=@'

import gzip
import json
from types import SimpleNamespace

class LocalFixture:
    def running(self):
        ctx.options.upstream_cert = False

    def request(self, flow):
        if flow.request.method == "GET":
            data = {"mapping": [{"new_field": "항목" + str(i)} for i in range(41)],
                    "conversation_id": "conv-test-42", "title": "이전 대화",
                    "long": "시작" + "힣" * 2200000 + "끝표식", "refreshToken": "PRIVATE_TEST"}
            flow.response = http.Response.make(200, json.dumps(data, ensure_ascii=False).encode(),
                {"content-type":"application/json; charset=utf-8","connection":"close"})
            flow.response.encode("gzip")
            return
        if flow.request.method == "PATCH":
            flow.response = http.Response.make(200, "업데이트 완료".encode(),
                {"content-type":"text/plain","connection":"close"})
            return
        flow.response = http.Response.make(200, json.dumps({
            "output":[{"role":"assistant","content":[{"type":"output_text","text":"응답 샘플"}]}],
            "encrypted_content":"PRIVATE_TEST","access_token":"PRIVATE_TEST",
        },ensure_ascii=False).encode(), {"content-type":"application/json","connection":"close"})

    def response(self, flow):
        if flow.request.method != "POST" or "viewer" not in flow.metadata:
            return
        ch = flow.metadata["viewer"]
        delta = json.dumps({"type":"response.output_text.delta","delta":"스트림 샘플"},ensure_ascii=False).encode()
        stream_class = FullStream if FULL else BodyStream
        stream = stream_class(ch, "gzip", show)
        packed = gzip.compress(b"event: custom.stream\r\nid: test-id\r\ndata: "+delta+b"\r\n\r\n")
        assert b"".join(stream.feed(packed[i:i+3]) for i in range(0,len(packed),3)) == packed
        stream.feed(b"")
        chat = stream_class(ch, "identity", show)
        private_path = "/message/metadata/access_token" if FULL else "/message/metadata"
        for change in [{"p":"/message/content/parts/0","o":"append","v":"첫 조각"},
                       {"v":"두번째 조각"},{"p":private_path,"v":"PRIVATE_TEST"},{"v":"PRIVATE_TEST"},
                       {"p":"/message/metadata/unrecognized","v":"알 수 없는 필드"}]:
            chat.feed(b"data: "+json.dumps(change).encode()+b"\n\n")
        chat.feed(b"")
        if FULL:
            nd = FullStream(ch, "identity", show, True)
            nd.feed(b'{"first":1}\n{"second":2,"password":"PRIVATE_TEST"}')
            nd.feed(b'')
            payload = 'data: {"access_token":"PRIVATE_TEST","time_to_first_token":42,"nested":"visible"}'
            frame = json.dumps({"data":payload, "other":'data: {"role":"developer","content":"PRIVATE_TEST"}',
                                "user_input":'text {"apiKey":"PRIVATE_TEST"}', "url":"https://example.org/?sig=PRIVATE_TEST",
                                "test":"\x1b[31m"}).encode()
            ws = SimpleNamespace(messages=[SimpleNamespace(from_client=False,content=frame)])
            addons[0].websocket_message(SimpleNamespace(websocket=ws,metadata=flow.metadata))
            for frame in [b'{"p":"/message","v":{"role":"system","content":"PRIVATE_TEST"}}',
                          b'{"v":"PRIVATE_TEST"}', b'{"p":"/message/content/parts/0","v":"PRIVATE_TEST"}',
                          b'{"p":"/message","v":{"role":"assistant","content":"visible-reply"}}']:
                ws = SimpleNamespace(messages=[SimpleNamespace(from_client=False,content=frame)])
                addons[0].websocket_message(SimpleNamespace(websocket=ws,metadata=flow.metadata))
        req = json.dumps({"type":"response.create","response":{"input":"웹소켓 질문","api_key":"PRIVATE_TEST"}},ensure_ascii=False).encode()
        for client, packet in [(True,req),(False,delta)]:
            ws = SimpleNamespace(messages=[SimpleNamespace(from_client=client,content=packet)])
            addons[0].websocket_message(SimpleNamespace(websocket=ws,metadata=flow.metadata))
addons.append(LocalFixture())
'@
    $src=[IO.File]::ReadAllText((Resolve-Path '.\probe\console_body.py').ProviderPath)
    $scriptText=$src+[Environment]::NewLine+$fixture
    if($Reload){
        [IO.File]::WriteAllText((Join-Path $addon 'next.tmp'),$scriptText,[Text.UTF8Encoding]::new($false))
        $scriptText=$scriptText.Replace('from codex_events import CodexEvents','').Replace(', CodexEvents(Path(__file__).resolve().parents[1] / "logs")','')
    }
    [IO.File]::WriteAllText((Join-Path $addon 'console_body.py'),$scriptText,[Text.UTF8Encoding]::new($false))
    $compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $exe=Join-Path $check 'body-check.exe'
    & $compiler /nologo /codepage:65001 /target:exe /platform:x64 "/out:$exe" windows\ConnectMiddleware.cs windows\BodyRelay.cs test\BodyRelayTests.cs
    if($LASTEXITCODE){throw 'Test build failed'}
    $started=Get-Date
    $mode=if($Full){'full'}else{'compact'}
    if($Reload){& $exe $mode reload}else{& $exe $mode}
    if($LASTEXITCODE){throw 'Body viewer test failed'}
    $eventFile=Get-ChildItem -LiteralPath (Join-Path $check 'logs') -Filter 'events-wire-*.jsonl' |
        Sort-Object Name -Descending | Select-Object -First 1
    if(!$eventFile -or $eventFile.LastWriteTime -lt $started){throw 'No new journal'}
    $events=Get-Content -LiteralPath $eventFile.FullName -Raw
    if($events -notmatch '"event":"request"' -or $events -notmatch '"model":"gpt-test"' -or
       $events -match 'PRIVATE_TEST|질문|응답|샘플|conv-test|/backend-api|access_token|instructions|encrypted_content|content'){
        throw 'Missing or unsafe event projection'
    }
    Write-Output 'PASS separate Codex event journal without conversation content'
}finally{Pop-Location}
