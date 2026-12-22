namespace Coroxy {
  enum TrayChoice { Cancel, Default, Hide }

  // Closing a monitor never stops the separately running collector.
  sealed class TrayPrompt {
    public readonly string Caption,Title,Detail,DefaultLabel,HideLabel,QuitLabel,NoTrayTitle,NoTrayDetail;
    public TrayPrompt(bool closing,bool probe,bool mac){
      string location=mac?"메뉴 막대":"트레이";
      QuitLabel=probe?"프로브 창 종료":"모니터 종료";
      Caption=(probe?"Coroxy 프로브":"Coroxy")+"   ·   "+(closing?"닫기":"최소화");
      Title="창을 "+location+"로 보낼까요?";
      HideLabel=location+"로 보내기";
      DefaultLabel=closing?QuitLabel:(mac?"Dock으로 최소화":"일반 최소화");
      string note=probe?"창을 종료하면 메모리 집계가 끝나고 원본 로그는 남습니다.":
                        "모니터를 종료해도 실행 중인 수집기는 DB 기록을 계속합니다.";
      Detail=location+"의 Coroxy 아이콘에서 창을 다시 열 수 있습니다.\n"+note;
      NoTrayTitle=closing?"모니터를 종료할까요?":"창을 최소화할까요?";
      NoTrayDetail="이 데스크톱에서는 트레이를 사용할 수 없습니다.\n"+note;
    }
  }
}
