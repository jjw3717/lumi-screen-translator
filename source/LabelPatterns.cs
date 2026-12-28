using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumi
{
    // v6.0.4 숫자·날짜·값이 든 짧은 이름표의 틀. 번역기는 이런 글을 자주 틀린다
    //  ("120 characters left" → "120 캐릭터 왼쪽", "3 May 2024" → "3 5월 2024", "7-day trial" → "7일 재판").
    //  글 전체가 틀과 맞을 때만 쓴다. 모르는 낱말이 하나라도 있으면 손대지 않고 번역기로 보낸다.
    internal static class LabelPatterns
    {
        // 자주 부르지 않는 짧은 글이라 Compiled 를 쓰지 않는다(켤 때마다 준비 시간이 든다)
        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string Num = @"(?:\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)";
        private const string Money = @"(?:(?:US|CA|AU|NZ|HK|[AC])?[$€£¥₩₹]\s?\d[\d,]*(?:\.\d{1,2})?)";

        private static Dictionary<string, string> Map(string pairs)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pair in pairs.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                map[pair.Substring(0, eq)] = pair.Substring(eq + 1);
            }
            return map;
        }

        // 세는 말. {0} 에 수가 들어간다. 여러 뜻으로 쓰이는 말(shares 공유/주식, characters 글자/등장인물)은 넣지 않는다
        private static readonly Dictionary<string, string> Units = Map(
            "view=조회수 {0}회|subscriber=구독자 {0}명|follower=팔로워 {0}명|following=팔로잉 {0}명|like=좋아요 {0}개|dislike=싫어요 {0}개|" +
            "comment=댓글 {0}개|reply=답글 {0}개|answer=답변 {0}개|question=질문 {0}개|review=리뷰 {0}개|rating=평가 {0}개|vote={0}표|point={0}점|" +
            "member=멤버 {0}명|user=사용자 {0}명|person={0}명|participant=참가자 {0}명|attendee=참석자 {0}명|guest=게스트 {0}명|friend=친구 {0}명|" +
            "customer=고객 {0}명|viewer=시청자 {0}명|player=플레이어 {0}명|student=학생 {0}명|contributor=기여자 {0}명|collaborator=공동 작업자 {0}명|" +
            "post=게시물 {0}개|video=동영상 {0}개|photo=사진 {0}장|picture=사진 {0}장|image=이미지 {0}개|star=별 {0}개|fork=포크 {0}개|" +
            "download=다운로드 {0}회|install=설치 {0}회|playlist=재생목록 {0}개|episode=에피소드 {0}개|season=시즌 {0}개|song=노래 {0}곡|track=트랙 {0}개|album=앨범 {0}개|" +
            "message=메시지 {0}개|email=이메일 {0}개|attachment=첨부 파일 {0}개|notification=알림 {0}개|mention=멘션 {0}개|reaction=반응 {0}개|thread=스레드 {0}개|" +
            "conversation=대화 {0}개|chat=채팅 {0}개|channel=채널 {0}개|contact=연락처 {0}개|device=장치 {0}대|app=앱 {0}개|event=이벤트 {0}개|product=제품 {0}개|" +
            "file=파일 {0}개|folder=폴더 {0}개|item=항목 {0}개|entry=항목 {0}개|record=레코드 {0}개|document=문서 {0}개|page={0}페이지|word=단어 {0}개|slide=슬라이드 {0}개|" +
            "row=행 {0}개|column=열 {0}개|cell=셀 {0}개|sheet=시트 {0}개|table=표 {0}개|layer=레이어 {0}개|line={0}줄|step={0}단계|tab=탭 {0}개|window=창 {0}개|" +
            "project=프로젝트 {0}개|repository=저장소 {0}개|issue=이슈 {0}개|pull request=풀 리퀘스트 {0}개|commit=커밋 {0}개|branch=브랜치 {0}개|task=작업 {0}개|job=작업 {0}개|" +
            "test=테스트 {0}개|check=검사 {0}개|request=요청 {0}개|order=주문 {0}건|transaction=거래 {0}건|update=업데이트 {0}개|change=변경 사항 {0}개|error=오류 {0}개|" +
            "warning=경고 {0}개|problem=문제 {0}개|result=결과 {0}개|search result=검색 결과 {0}개|match=일치 항목 {0}개|extension=확장 프로그램 {0}개|plugin=플러그인 {0}개|" +
            "session=세션 {0}개|connection=연결 {0}개|group=그룹 {0}개|lesson=강의 {0}개|night={0}박|attempt=시도 {0}회|credit=크레딧 {0}개|knot={0}노트|label=레이블 {0}개");
        // '남음' 과 함께일 때만 뜻이 하나로 정해지는 말
        private static readonly Dictionary<string, string> UnitsLeft = Map("character={0}자|seat=좌석 {0}개|spot={0}자리|room=객실 {0}개|ticket=티켓 {0}장|try=시도 {0}회");

        private static readonly Dictionary<string, string> States = Map(
            "selected=선택됨|found=찾음|available=사용 가능|remaining=남음|left=남음|online=접속 중|connected=연결됨|changed=변경됨|modified=수정됨|edited=수정됨|updated=업데이트됨|" +
            "uploaded=업로드됨|downloaded=다운로드됨|deleted=삭제됨|removed=제거됨|added=추가됨|copied=복사됨|moved=이동됨|installed=설치됨|completed=완료|done=완료|failed=실패|" +
            "passed=통과|skipped=건너뜀|pending=대기 중|waiting=대기 중|open=열림|closed=닫힘|saved=저장됨|imported=가져옴|exported=내보냄|created=생성됨|sent=보냄|received=받음|" +
            "unread=읽지 않음|missing=없음|hidden=숨김|pinned=고정됨|archived=보관됨|blocked=차단됨|restored=복원됨|processed=처리됨|loaded=불러옴|synced=동기화됨|merged=병합됨|active=활성");
        // "Deleted 5 items" 처럼 앞에 올 수 있는 말(States 에서 뜻을 찾는다)
        private static readonly HashSet<string> PastFirst = new HashSet<string>(
            ("selected found changed modified edited updated uploaded downloaded deleted removed added copied moved installed completed skipped saved imported exported created " +
             "sent received pinned archived blocked restored processed loaded synced merged").Split(' '), StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> Adjectives = Map(
            "new=새|unread=읽지 않은|open=열린|closed=닫힌|pending=대기 중인|active=활성|failed=실패한|completed=완료된|upcoming=예정된|selected=선택한|other=다른|shared=공유된|" +
            "hidden=숨긴|missing=누락된|available=사용 가능한|recent=최근|saved=저장된|unsaved=저장되지 않은|similar=비슷한|related=관련|additional=추가|remaining=남은|" +
            "connected=연결된|deleted=삭제된|archived=보관된|blocked=차단된|public=공개|private=비공개|free=무료|installed=설치된");
        // 단위 없이 수와 상태만 있는 것
        private static readonly Dictionary<string, string> Alone = Map(
            "new=새 항목 {0}개|unread=읽지 않음 {0}개|online={0}명 접속 중|watching={0}명이 보는 중|selected={0}개 선택됨|completed={0}개 완료|done={0}개 완료|failed={0}개 실패|" +
            "passed={0}개 통과|skipped={0}개 건너뜀|pending={0}개 대기 중|open={0}개 열림|closed={0}개 닫힘|left={0}개 남음|remaining={0}개 남음|installed={0}개 설치됨|" +
            "added={0}개 추가됨|removed={0}개 제거됨|modified={0}개 수정됨|deleted={0}개 삭제됨|changed={0}개 변경됨|available={0}개 사용 가능|found={0}개 찾음|total=전체 {0}개|" +
            "going={0}명 참석|interested={0}명 관심");
        private static readonly Dictionary<string, string> Commands = Map(
            "view=보기|see=보기|show=보기|hide=숨기기|delete=삭제|remove=제거|move=이동|copy=복사|download=다운로드|upload=업로드|share=공유|install=설치|update=업데이트|" +
            "import=가져오기|export=내보내기|restore=복원|archive=보관|select=선택|open=열기|close=닫기|send=보내기|add=추가|save=저장|review=검토|load=불러오기|merge=병합|print=인쇄|edit=편집");
        private static readonly Dictionary<string, string> Running = Map(
            "copying=복사 중|deleting=삭제 중|removing=제거 중|moving=이동 중|uploading=업로드 중|downloading=다운로드 중|installing=설치 중|updating=업데이트 중|importing=가져오는 중|" +
            "exporting=내보내는 중|processing=처리 중|loading=불러오는 중|syncing=동기화 중|scanning=검사 중|sending=보내는 중|saving=저장 중|restoring=복원 중|analyzing=분석 중|checking=확인 중");

        // "Posted on May 3", "Expires in 3 days": 때를 나타내는 말과 함께 쓰이는 동사
        private static readonly Dictionary<string, string> WhenVerbs = Map(
            "posted=게시됨|published=게시됨|updated=업데이트됨|modified=수정됨|edited=수정됨|changed=변경됨|revised=수정됨|created=생성됨|synced=동기화됨|saved=저장됨|added=추가됨|" +
            "uploaded=업로드됨|downloaded=다운로드됨|opened=열림|closed=닫힘|merged=병합됨|committed=커밋됨|pushed=푸시됨|deployed=배포됨|released=출시됨|started=시작됨|ended=종료됨|" +
            "finished=완료됨|completed=완료됨|joined=가입|registered=등록됨|sent=보냄|received=받음|viewed=조회함|visited=방문함|used=사용|seen=읽음|active=활동|commented=댓글 남김|" +
            "replied=답글 남김|asked=질문함|answered=답변함|purchased=구매함|ordered=주문함|delivered=배송됨|shipped=발송됨|installed=설치됨|expired=만료됨|expires=만료|expiring=만료|" +
            "starts=시작|begins=시작|starting=시작|ends=종료|ending=종료|due=마감|arrives=도착|arriving=도착|renews=갱신|renewed=갱신됨|retrying=다시 시도|retry=다시 시도|" +
            "ships=발송|restarting=다시 시작|founded=설립|established=설립|built=빌드됨|scanned=검사함|checked=확인함|resolved=해결됨|cancelled=취소됨|canceled=취소됨|scheduled=예약됨|" +
            "submitted=제출됨|archived=보관됨|deleted=삭제됨|removed=제거됨|recorded=녹화됨");
        private static readonly Dictionary<string, string> YearVerbs = Map("built=건축|opened=개장|closed=폐쇄|recorded=기록|published=발행|released=출시");
        private static readonly Dictionary<string, string> WhenWords = Map(
            "just now=방금|now=지금|today=오늘|yesterday=어제|tomorrow=내일|tonight=오늘 밤|last night=어젯밤|last week=지난주|last month=지난달|last year=작년|this week=이번 주|" +
            "this month=이번 달|this year=올해|next week=다음 주|next month=다음 달|next year=내년|a moment ago=방금|moments ago=방금|a few seconds ago=방금|a few minutes ago=몇 분 전|" +
            "a few hours ago=몇 시간 전|a few days ago=며칠 전|a few weeks ago=몇 주 전|a few months ago=몇 달 전|a few years ago=몇 년 전|" +
            "monday=월요일|tuesday=화요일|wednesday=수요일|thursday=목요일|friday=금요일|saturday=토요일|sunday=일요일");

        private static readonly Dictionary<string, string> PlaceNouns = Map(
            "slide=슬라이드|question=문제|item=항목|image=이미지|photo=사진|result=결과|match=일치 항목|row=행|line=줄|record=레코드|file=파일|frame=프레임|sheet=시트|section=섹션|" +
            "chapter=챕터|lesson=강의|round=라운드|level=레벨|part=파트|day=일차|week=주차|episode=에피소드|problem=문제|card=카드|tip=팁|task=작업|message=메시지|video=동영상|track=트랙");

        private const string UnitRx = @"seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|wks?|months?|mos?|years?|yrs?|[smhdwy]";
        private static readonly Regex SpanRx = new Regex(
            @"^(?:(?<pre>about|around|approximately|approx\.?|~|almost|nearly|over|more than|less than|under|at least|up to)\s*)?(?<n>\d+(?:\.\d+)?|an?|one)\s*-?\s*(?<u>" + UnitRx +
            @")(?:\s*,?\s*(?:and\s+)?(?<n2>\d+)\s*(?<u2>" + UnitRx + @"))?$", Opt);
        private static readonly Regex LeftRx = new Regex(@"^(?<only>only\s+)?(?<d>.+?)\s+(?:left|remaining|to go)$", Opt);
        private static readonly Regex AgoRx = new Regex(@"^(?<d>.+?)\s+ago$", Opt);
        private static readonly Regex InRx = new Regex(@"^in\s+(?<d>.+)$", Opt);
        private static readonly Regex ReadRx = new Regex(@"^(?<n>\d+)\s*-?\s*min(?:ute)?s?\s+read$", Opt);
        private static readonly Regex LastRx = new Regex(@"^(?<w>last|past|previous|next|first)\s+(?<d>\d+\s+.+)$", Opt);
        private static readonly Regex TrialRx = new Regex(@"^(?<d>\d+)[\s-]+(?<u>day|week|month)s?\s+(?<free>free\s+)?trial$", Opt);
        private static readonly Regex DoForRx = new Regex(@"^(?<v>mute|snooze|pause|block|hide|turn off)\s+for\s+(?<d>.+)$", Opt);
        private static readonly Dictionary<string, string> DoFor = Map("mute=음소거|snooze=알림 일시 중지|pause=일시 중지|block=차단|hide=숨기기|turn off=끄기");
        private static readonly Regex NamedSpanRx = new Regex(@"^(?<k>time left|time remaining|remaining time|estimated time(?: remaining| left)?|elapsed time|total time|eta):?\s+(?<d>.+)$", Opt);
        private static readonly Regex DayAtRx = new Regex(@"^(?<day>today|yesterday|tomorrow|tonight|(?:mon|tues|wednes|thurs|fri|satur|sun)day)(?:,|\s+at)?\s+(?<t>\d.*)$", Opt);
        private static readonly Regex ClockRx = new Regex(@"^(?<h>\d{1,2})(?<mi>(?::\d{2}){1,2})?\s*(?<ap>[ap]\.?m\.?)?$", Opt);
        private static readonly Regex ClockRangeRx = new Regex(@"^(?<a>\d{1,2}(?::\d{2})?\s*[ap]\.?m\.?)\s*(?:-|–|—|to)\s*(?<b>\d{1,2}(?::\d{2})?\s*[ap]\.?m\.?)$", Opt);

        private const string Mon = @"(?<m>jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sept?(?:ember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\.?";
        private const string Wd = @"(?:(?<w>mon(?:day)?|tue(?:s(?:day)?)?|wed(?:nesday)?|thu(?:rs?(?:day)?)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)\.?,?\s+)?";
        private const string Day = @"(?<d>0?[1-9]|[12]\d|3[01])(?:st|nd|rd|th)?";
        private const string Year = @"(?<y>(?:19|20)\d{2})";
        private const string At = @"(?:,?\s+(?:at\s+)?(?<t>\d{1,2}(?::\d{2}){0,2}\s*(?:[ap]\.?m\.?)?))?";
        private static readonly Regex MonthFirst = new Regex("^" + Wd + Mon + @"\s+" + Day + @"(?:,?\s+" + Year + ")?" + At + "$", Opt);
        private static readonly Regex DayFirst = new Regex("^" + Wd + Day + @"\s+(?:of\s+)?" + Mon + @"(?:,?\s+" + Year + ")?" + At + "$", Opt);
        private static readonly Regex MonthYear = new Regex("^" + Mon + @",?\s+" + Year + "$", Opt);
        private static readonly Regex DayRange = new Regex("^" + Mon + @"\s+" + Day + @"\s*[-–—]\s*(?<e>[12]\d|3[01]|0?[1-9])(?:,?\s+" + Year + ")?$", Opt);
        private static readonly Regex DateRange = new Regex(@"^(?<a>[A-Za-z0-9][^–—]*?\d)\s+(?:-|–|—|to)\s+(?<b>\S.*)$", Opt);
        private static readonly Regex YearOnly = new Regex(@"^(?:19|20)\d{2}$", Opt);
        private static readonly Regex DottedAmPm = new Regex(@"\b[ap]\.\s?m\.$", Opt);

        private const string Per = @"\s*(?:/|\bper\s+|\ban?\s+)\s*(?<u1>month|mo|year|yr|week|wk|day|hour|hr|night|user|seat|member|editor|person|item|unit|piece)\b\.?(?:\s*(?:/|\bper\s+)\s*(?<u2>month|mo|year|yr)\b\.?)?";
        private static readonly Regex EachRx = new Regex(@"^(?<p>" + Money + @")\s+each$", Opt);
        private static readonly Regex FromRx = new Regex(@"^(?<w>from|starting at|starting from|starts at|starts from|as low as)\s+(?<p>" + Money + ")(?<per>" + Per + ")?$", Opt);
        private static readonly Regex PerRx = new Regex("^(?<p>" + Money + ")" + Per + @"(?:,?\s*\(?(?:billed|paid)\s+(?<b>monthly|annually|yearly)\)?)?$", Opt);
        private static readonly Regex OffRx = new Regex(@"^(?:(?<save>save|get|take|extra)\s+)?(?<up>up to\s+)?(?:an?\s+extra\s+)?(?<v>" + Money + @"|\d{1,3}\s?%)(?<off>\s*off)?$", Opt);

        private const string Size = @"\d+(?:[.,]\d+)?\s?(?:KB|MB|GB|TB)";
        private static readonly Regex SizeOfRx = new Regex("^(?<a>" + Size + @")\s*(?:of|/)\s*(?<b>" + Size + @")(?:\s+(?<st>used|free|available))?$", Opt);
        private static readonly Regex OutOfRx = new Regex(@"^(?:rated\s+)?(?<a>\d+(?:\.\d+)?)\s+out\s+of\s+(?<b>\d+)(?<star>\s+stars?)?$", Opt);
        private static readonly Regex PlaceOfRx = new Regex(@"^(?<k>[a-z]+)\s+(?<a>\d[\d,]*)\s+of\s+(?<b>\d[\d,]*)$", Opt);
        private static readonly Regex RangeOfRx = new Regex(@"^(?:results?|items?|rows?|records?)?\s*(?<a>\d[\d,]*)\s*[-–—]\s*(?<b>\d[\d,]*)\s+of\s+(?<about>about\s+)?(?<c>\d[\d,]*)(?:\s+(?<u>[a-z]+))?$", Opt);
        private static readonly Regex CountOfRx = new Regex(@"^(?:(?<v>[a-z]+)\s+)?(?<a>\d[\d,]*)\s+of\s+(?<b>\d[\d,]*)(?:\s+(?<u>(?:(?:pull|search)\s+)?[a-z]+))?(?:\s+(?<st>[a-z]+))?$", Opt);
        private static readonly Regex HelpfulRx = new Regex(@"^(?:(?<a>\d[\d,]*)\s+of\s+)?(?<b>\d[\d,]*)\s+(?:people|person|users?|customers?|readers?)\s+found\s+this\s+(?:review\s+|answer\s+|article\s+|comment\s+)?(?:to be\s+)?(?:helpful|useful)$", Opt);
        private static readonly Regex NumberedRx = new Regex(@"^(?<k>line|section|week|part|top)\s+(?<n>\d+(?:\.\d+)*)$", Opt);
        private static readonly Regex LineColumnRx = new Regex(@"^(?:ln|line)\s+(?<a>\d+),?\s*(?:col|column)\s+(?<b>\d+)$", Opt);
        private static readonly Regex ByPeopleRx = new Regex(@"^(?<v>seen|liked|viewed|read|followed|used|shared)\s+by\s+(?<n>" + Num + @")(?<k>[KMB])?(?:\s+(?<w>people|others|users))?$", Opt);
        private static readonly Regex AmountToken = new Regex(@"^(?<n>" + Num + @")(?<k>[KMB])?(?<p>\+)?$", Opt);
        private static readonly Regex BusinessRx = new Regex(@"^(?<in>within\s+)?(?<a>\d+)(?:\s?(?:-|–|to)\s?(?<b>\d+))?\s+(?:business|working)\s+days?$", Opt);
        // 도면·문서의 표제: "SECTION A-A", "DETAIL B", "REV. A", "SCALE 1:100", "DRAWING NO. C-101"
        private static readonly Regex SectionRx = new Regex(@"^(?<k>typical\s+(?:cross\s+)?section|cross\s+section|section|detail|view)\s+(?<a>[A-Z]|\d{1,2})(?:\s?[-–]\s?(?<b>\k<a>)(?<q>['\u2019\u2032])?)?$", Opt);
        private static readonly Regex RevisionRx = new Regex(@"^rev(?:ision|\.)?\s+(?<n>[A-Z]|\d{1,3})$", Opt);
        private static readonly Regex RatioRx = new Regex(@"^(?<k>scale|slope)\s*[:=]?\s*(?<r>1\s?[:/]\s?\d[\d.,]*)$", Opt);
        private static readonly Regex SeeRx = new Regex(@"^(?:see|refer\s+to)\s+(?<x>.+)$", Opt);
        private static readonly Regex NoteRx = new Regex(@"^notes?\s+(?<n>\d{1,3}(?:\s?(?:,|&|-|–|~)\s?\d{1,3})?)$", Opt);
        private static readonly Regex AllInRx = new Regex(@"^(?<no>\(?\d{1,2}[.)]\s+)?all\s+(?<k>dimensions|elevations|depths)\s+(?:are|shall\s+be)\s+(?:given\s+|shown\s+)?in\s+(?<u>millimet(?:er|re)s?|mm|met(?:er|re)s?|m|centimet(?:er|re)s?|cm)(?<ex>\s+(?:unless|except)\s+[a-z ]+)?\.?$", Opt);
        private static readonly Regex NumberOfRx = new Regex(@"^(?<k>drawing|dwg|sheet|document|doc|invoice|purchase order|po|order|serial|part|contract|project|job|reference|ref|item|model|tracking|registration|permit|report|test|sample|borehole|pile|lot|ticket|customer|employee|revision|rev|certificate|bid|tender|page|phone|mobile|tel|fax)\.?\s*(?:no\b\.?|number\b)\s*:?\s*(?<v>(?=\S*\d)[A-Za-z0-9./_#-]+)?$", Opt);
        private static readonly Regex ByRx = new Regex(@"^(?<k>[a-z]+)\s+by\s*:\s*(?<who>\S.{1,39})$", Opt);
        private static readonly Dictionary<string, string> ByNames = Map(
            "approved=승인자|checked=검토자|reviewed=검토자|designed=설계자|drawn=작성자|prepared=작성자|created=만든 사람|written=글쓴이|posted=게시자|published=게시자|edited=편집자|" +
            "updated=수정한 사람|modified=수정한 사람|uploaded=올린 사람|submitted=제출자|reported=보고자|requested=요청자|verified=확인자|signed=서명자|assigned=지정한 사람|sent=보낸 사람");
        private static readonly Dictionary<string, string> NumberNames = Map(
            "drawing=도면 번호|dwg=도면 번호|sheet=시트 번호|document=문서 번호|doc=문서 번호|invoice=송장 번호|order=주문 번호|serial=일련번호|part=부품 번호|contract=계약 번호|" +
            "project=프로젝트 번호|reference=참조 번호|ref=참조 번호|item=항목 번호|model=모델 번호|tracking=운송장 번호|registration=등록 번호|tel=전화번호|fax=팩스 번호|" +
            "purchase order=발주 번호|po=발주 번호|job=작업 번호|permit=허가 번호|report=보고서 번호|test=시험 번호|sample=시료 번호|borehole=시추공 번호|pile=말뚝 번호|lot=로트 번호|" +
            "ticket=티켓 번호|customer=고객 번호|employee=사원 번호|revision=개정 번호|rev=개정 번호|certificate=인증서 번호|bid=입찰 번호|tender=입찰 번호|page=페이지 번호|phone=전화번호|mobile=휴대전화 번호");

        // 이름 + 상태("File deleted" → "파일 삭제됨"). 번역기는 이런 글을 단추 이름("파일 삭제")이나 꾸미는 말("생성된 보고서")로 옮긴다
        private static readonly Dictionary<string, string> Things = Map(
            "file=파일|folder=폴더|document=문서|image=이미지|photo=사진|picture=사진|video=동영상|report=보고서|account=계정|profile=프로필|password=비밀번호|email=이메일|message=메시지|comment=댓글|" +
            "reply=답글|post=게시물|review=리뷰|rating=평점|feedback=피드백|link=링크|item=항목|product=제품|order=주문|payment=결제|refund=환불|return=반품|delivery=배송|shipment=배송|coupon=쿠폰|" +
            "discount=할인|card=카드|credit card=신용카드|cart=장바구니|address=주소|email address=이메일 주소|phone number=전화번호|ticket=티켓|task=작업|job=작업|print job=인쇄 작업|operation=작업|test=테스트|" +
            "build=빌드|deployment=배포|backup=백업|upload=업로드|download=다운로드|installation=설치|setup=설치|update=업데이트|import=가져오기|export=내보내기|sync=동기화|scan=검사|search=검색|" +
            "connection=연결|device=장치|server=서버|printer=프린터|session=세션|token=토큰|subscription=구독|membership=멤버십|invitation=초대장|request=요청|meeting=회의|call=통화|recording=녹화|event=이벤트|" +
            "appointment=예약|booking=예약|reservation=예약|flight=항공편|gate=탑승구|seat=좌석|user=사용자|member=멤버|guest=게스트|participant=참가자|contact=연락처|friend=친구|change=변경 사항|setting=설정|" +
            "filter=필터|history=기록|cache=캐시|cookies=쿠키|note=메모|page=페이지|project=프로젝트|branch=브랜치|issue=이슈|pull request=풀 리퀘스트|commit=커밋|extension=확장 프로그램|plugin=플러그인|app=앱|" +
            "form=양식|survey=설문 조사|vote=투표|code=코드|text=텍스트|data=데이터|certificate=인증서|license=라이선스|payment method=결제 수단|draft=초안|status=상태|name=이름|title=제목|description=설명|" +
            "location=위치|language=언어|playlist=재생목록|song=노래|channel=채널|group=그룹|team=팀|workspace=작업 영역|tab=탭|window=창|bookmark=북마크|screenshot=스크린샷|alarm=알람|reminder=미리 알림|" +
            "notification=알림|timer=타이머|transaction=거래|deposit=입금|invoice=청구서|receipt=영수증|disk=디스크|disk space=디스크 공간|storage=저장 공간|storage space=저장 공간|inbox=받은 편지함|trash=휴지통|" +
            "battery=배터리|memory=메모리|ink=잉크|toner=토너|query=쿼리|table=표|record=레코드|row=행|database=데이터베이스|service=서비스|process=프로세스|script=스크립트|conversion=변환|verification=인증|" +
            "authentication=인증|login=로그인|sign in=로그인|sign-in=로그인|log in=로그인|registration=등록|checkout=결제|check-in=체크인|migration=마이그레이션|playback=재생|screen sharing=화면 공유|camera=카메라|" +
            "microphone=마이크|sound=소리|bluetooth=블루투스|network=네트워크|internet=인터넷|dark mode=다크 모드|airplane mode=비행기 모드|caption=자막|subtitle=자막|price=가격|key=키|detail=세부 정보|" +
            "screen=화면|computer=컴퓨터|menu=메뉴|calendar=캘린더|map=지도|theme=테마|background=배경|font=글꼴|color=색상|chart=차트|slide=슬라이드|column=열|cell=셀|category=카테고리|tag=태그|label=레이블|" +
            "attachment=첨부 파일|signature=서명|template=템플릿|result=결과|log=로그|question=질문|answer=답변|schedule=일정|customer=고객|username=사용자 이름|version=버전|gift card=기프트 카드|repository=저장소");
        private static readonly Dictionary<string, string> Happened = Map(
            "added=추가됨|removed=제거됨|deleted=삭제됨|created=생성됨|updated=업데이트됨|changed=변경됨|modified=수정됨|edited=수정됨|saved=저장됨|copied=복사됨|moved=이동됨|renamed=이름 변경됨|uploaded=업로드됨|" +
            "downloaded=다운로드됨|sent=보냄|received=받음|cancelled=취소됨|canceled=취소됨|confirmed=확인됨|approved=승인됨|rejected=거부됨|declined=거부됨|denied=거부됨|submitted=제출됨|posted=게시됨|" +
            "published=게시됨|generated=생성됨|resolved=해결됨|merged=병합됨|assigned=할당됨|completed=완료|complete=완료|finished=완료|started=시작됨|ended=종료됨|stopped=중지됨|paused=일시 중지됨|" +
            "resumed=다시 시작됨|failed=실패|succeeded=성공|successful=성공|passed=통과|expired=만료됨|renewed=갱신됨|suspended=정지됨|locked=잠김|unlocked=잠금 해제됨|verified=인증됨|connected=연결됨|" +
            "disconnected=연결 끊김|restored=복원됨|recovered=복구됨|installed=설치됨|uninstalled=제거됨|applied=적용됨|cleared=지워짐|discarded=취소됨|scheduled=예약됨|postponed=연기됨|delayed=지연됨|" +
            "requested=요청됨|issued=발급됨|processed=처리됨|queued=대기 중|pending=대기 중|imported=가져옴|exported=내보냄|synced=동기화됨|archived=보관됨|enabled=사용 중|disabled=사용 안 함|blocked=차단됨|" +
            "unblocked=차단 해제됨|hidden=숨김|pinned=고정됨|unpinned=고정 해제됨|selected=선택됨|invited=초대됨|linked=연결됨|unlinked=연결 해제됨|shared=공유됨|translated=번역됨|printed=인쇄됨|" +
            "activated=활성화됨|deactivated=비활성화됨|registered=등록됨|refunded=환불됨|detected=감지됨|required=필요|unavailable=사용 불가|ready=준비됨|corrupted=손상됨|damaged=손상됨");
        // 이름에 따라 뜻이 갈리는 상태. 여기 적힌 이름 뒤에서만 쓴다("Ticket closed" 는 닫힘이지만 "Account closed" 는 해지다)
        private static readonly Dictionary<string, string> HappenedTo = PairMap(
            "closed:file,window,tab,project,ticket,issue,pull request=닫힘|opened:file,window,tab,project,ticket,issue,pull request=열림|reopened:ticket,issue,pull request=다시 열림|" +
            "online:server,printer,device,network,service=온라인|offline:server,printer,device,network,service,internet=오프라인|joined:user,member,guest,participant,friend=참여함|" +
            "left:user,member,guest,participant=나감|on:camera,microphone,sound,bluetooth,notification,location,dark mode,airplane mode,screen sharing,caption,subtitle=켜짐|" +
            "off:camera,microphone,sound,bluetooth,notification,location,dark mode,airplane mode,screen sharing,caption,subtitle=꺼짐|muted:microphone,sound,call,user,channel,notification=음소거됨|" +
            "landed:flight=착륙함|departed:flight=출발함|arrived:flight=도착함|low:battery,ink,toner,memory,storage,disk space,storage space=부족|full:disk,storage,memory,inbox,trash=가득 참|" +
            "full:battery=완전히 충전됨|empty:folder,cart,trash,inbox,file,project,playlist,group,table=비어 있음|delivered:message,email,notification=전송됨|delivered:order,item,product,shipment=배송됨|" +
            "shipped:order,item,product,shipment=발송됨|confirmed:appointment,booking,reservation,meeting,flight,seat=확정됨|received:order,request,ticket,form=접수됨|received:payment=확인됨|" +
            "issued:refund=처리됨|cleared:filter=해제됨|paid:invoice,order=결제됨|missing:file,image,data,page,item,key=없음|restored:connection,network,service,internet=복구됨|" +
            "scheduled:appointment,booking,reservation=잡힘|booked:appointment=잡힘|delivered:shipment,delivery=완료|disconnected:connection=끊김|declined:invitation,request,call,meeting=거절됨|" +
            "verified:address,code,data,password,signature,backup,download,upload,file,document,image,payment,order,certificate,connection=확인됨|failed:message,email,notification,invitation=전송 실패|" +
            "failed:disk,battery=고장|failed:printer,camera,microphone,device,memory,server,network,service,computer=오류|enabled:user=활성화됨|disabled:user=비활성화됨|received:deposit=확인됨|received:return=접수됨");
        private static readonly Dictionary<string, string> NotYet = Map(
            "available=사용 불가|supported=지원되지 않음|responding=응답 없음|connected=연결되지 않음|saved=저장되지 않음|sent=보내지 못함|detected=감지되지 않음|verified=인증되지 않음|installed=설치되지 않음|" +
            "selected=선택되지 않음|configured=설정되지 않음|allowed=허용되지 않음|enabled=사용 안 함|required=필요 없음|included=포함되지 않음|ready=준비되지 않음|working=작동하지 않음|synced=동기화되지 않음|" +
            "shared=공유되지 않음|updated=업데이트되지 않음|deleted=삭제되지 않음|uploaded=업로드되지 않음|downloaded=다운로드되지 않음|applied=적용되지 않음|recognized=인식되지 않음|loaded=불러오지 못함|activated=활성화되지 않음");
        private static readonly Dictionary<string, string> Places = Map(
            "clipboard=클립보드|cart=장바구니|trash=휴지통|favorites=즐겨찾기|wishlist=위시리스트|watchlist=관심 목록|library=라이브러리|playlist=재생목록|calendar=캘린더|queue=대기열|desktop=바탕 화면");
        private static readonly Regex StatedRx = new Regex(@"^(?:(?<a>all|new|your|the)\s+)?(?<x>(?!not\b|already\b)[a-z-]+(?:\s(?!not\b|already\b)[a-z]+)?)\s+(?:(?<how>not|already)\s+)?(?<v>[a-z]+)" +
            @"(?:\s+to\s+(?:your\s+|the\s+)?(?<to>[a-z]+))?$", Opt);

        // "state:thing,thing=우리말" → "state:thing" 마다 하나씩
        private static Dictionary<string, string> PairMap(string rules)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> rule in Map(rules))
            {
                int colon = rule.Key.IndexOf(':');
                foreach (string thing in rule.Key.Substring(colon + 1).Split(',')) map[rule.Key.Substring(0, colon + 1) + thing] = rule.Value;
            }
            return map;
        }

        private static string Stated(string s)
        {
            Match m = StatedRx.Match(s);
            if (!m.Success) return null;
            string x = m.Groups["x"].Value, v = m.Groups["v"].Value, ko, state, place;
            if (!Things.TryGetValue(x, out ko))
            {
                int last = x.LastIndexOf(' ') + 1;
                x = x.Substring(0, last) + Singular(x.Substring(last));
                if (!Things.TryGetValue(x, out ko)) return null;
            }
            if (string.Equals(m.Groups["x"].Value, "caption", StringComparison.OrdinalIgnoreCase)) ko = "캡션";      // 사진 아래에 적는 글. 여럿(captions)은 자막
            string a = m.Groups["a"].Value.ToLowerInvariant();
            if (a == "all") ko = "모든 " + ko; else if (a == "new") ko = "새 " + ko;
            if (string.Equals(m.Groups["how"].Value, "not", StringComparison.OrdinalIgnoreCase))
            {
                if (m.Groups["to"].Success) return null;
                if (string.Equals(v, "found", StringComparison.OrdinalIgnoreCase)) return ko + (EndsInConsonant(ko) ? "을" : "를") + " 찾을 수 없음";
                return NotYet.TryGetValue(v, out state) ? ko + " " + state : null;
            }
            bool already = m.Groups["how"].Success;
            if (already && string.Equals(v, "exists", StringComparison.OrdinalIgnoreCase)) return m.Groups["to"].Success ? null : ko + (EndsInConsonant(ko) ? "이" : "가") + " 이미 있음";
            if (!HappenedTo.TryGetValue(v + ":" + x, out state) && !Happened.TryGetValue(v, out state)) return null;
            if (!m.Groups["to"].Success) return ko + (already ? " 이미 " : " ") + state;
            // "Link copied to clipboard" → "클립보드에 링크 복사됨", "Items moved to trash" → "휴지통으로 항목 이동됨"
            if (already || !Places.TryGetValue(m.Groups["to"].Value, out place)) return null;
            switch (v.ToLowerInvariant())
            {
                case "copied": case "added": case "saved": return place + "에 " + ko + " " + state;
                case "moved": return place + (EndsInConsonant(place) && (place[place.Length - 1] - '가') % 28 != 8 ? "으로 " : "로 ") + ko + " " + state;
                default: return null;
            }
        }

        // 시키는 말 + 이름("Disable comments" → "댓글 사용 안 함"). 번역기는 이런 단추 글을 자주 틀린다
        //  ("Disable comments" → "댓글 사용", "Resume download" → "이력서 다운로드", "Export report" → "수출 보고서", "Open window" → "열린 창").
        //  두 낱말이 한 이름이 되는 것("Download history" 다운로드 기록, "Share price" 주가, "Export settings" 내보내기 설정)은 넣지 않는다
        private const string Acts = "call,meeting,recording,backup,scan,sync,build,test,task,job,timer,download,upload,update,installation,setup,import,export,service,server,process,playback,video,survey,script," +
            "session,screen sharing,conversion,deployment,migration,search";
        private const string Switches = "camera,microphone,sound,bluetooth,notification,location,dark mode,airplane mode,screen sharing,caption,subtitle,sync,backup,alarm,reminder,cookies,comment,extension,plugin," +
            "service,device,account,user,filter";
        private const string Papers = "file,document,image,photo,picture,video,report,invoice,receipt,form,certificate";
        private static readonly Dictionary<string, string> Orders = PairMap(
            "add:*=추가|delete:*=삭제|remove:*=제거|edit:*=편집|edit:history,menu=|create:*=만들기|rename:*=이름 바꾸기|manage:*=관리|hide:*=숨기기|select:*=선택|choose:*=선택|send:*=보내기|send:history=|copy:*=복사|" +
            "turn on:" + Switches + "=켜기|turn off:" + Switches + "=끄기|enable:" + Switches + "=사용|disable:" + Switches + "=사용 안 함|enable:user=활성화|disable:user=비활성화|" +
            "start:" + Acts + "=시작|stop:" + Acts + "=중지|pause:" + Acts + "=일시 중지|resume:" + Acts + "=계속|restart:" + Acts + ",app,device,computer=다시 시작|" +
            "end:call,meeting,session,recording,task,process,screen sharing,event,test=종료|run:script,test,query,scan,backup,build,job,task,process,service,app,migration,import,export,search=실행|" +
            "change:password,email,address,email address,phone number,name,username,title,description,language,location,photo,picture,image,profile,setting,status,card,payment method,account,seat,subscription," +
            "reservation,appointment,booking,group,team,device,app,price,theme,background,font,color,category,version=변경|" +
            "update:app,profile,password,email,address,email address,phone number,payment method,card,account,file,document,extension,plugin,data,location,description,cart,page,name=업데이트|" +
            "view:" + Papers + ",profile,order,cart,history,page,event,comment,folder,project,message,notification,ticket,map,calendar,schedule,detail,request,transaction,issue,pull request,commit,group,team,member," +
            "screenshot,reply,review,rating,status,draft,playlist,channel,product,item,result,log,attachment,answer,question=보기|" +
            "show:password,notification,history,comment,caption,subtitle,detail,file,folder,image,photo,message,reply,table,tab,row,column,description,transaction,status,result,menu,map,calendar,answer,label=표시|" +
            "open:file,folder,document,link,image,photo,picture,video,project,app,window,tab,page,setting,camera,calendar,message,email,inbox,profile,report,playlist,channel,workspace,note,trash,menu,map,attachment," +
            "log=열기|close:file,window,tab,project,document,app,menu,ticket,issue,pull request=닫기|" +
            "save:" + Papers + ",page,setting,change,draft,project,link,password,address,card,profile,note,code,text,message,recording,playlist,screenshot,data,template,result=저장|" +
            "move:file,folder,item,message,task,event,card,page,photo,image=이동|upload:" + Papers + ",folder,screenshot,data,app=업로드|" +
            "download:" + Papers + ",app,data,update,plugin,extension,song,attachment,template=다운로드|install:app,update,extension,plugin,certificate,service,font,theme=설치|uninstall:app,update,extension,plugin,service=제거|" +
            "cancel:order,subscription,meeting,booking,reservation,appointment,download,upload,update,request,installation,setup,flight,membership,event,delivery,payment,transaction,backup,scan,sync,search,task,job," +
            "print job,invitation,call,return,refund=취소|restore:file,folder,message,item,project,page,tab,window,backup,setting,data,photo,image,email,database,session,version=복원|" +
            "archive:file,folder,message,item,project,email,channel,post,report=보관|share:" + Papers + ",link,folder,location,playlist,post,note,page,project,screenshot,profile,recording,event,item,product,contact," +
            "code,data,song,screen,calendar=공유|print:" + Papers + ",page,ticket,message,email,order,screenshot,table,label,map=인쇄|" +
            "connect:device,account,printer,bluetooth,microphone,camera,database,server,network,app,service,repository=연결|disconnect:device,account,printer,bluetooth,microphone,camera,database,server,network,app," +
            "service,repository=연결 해제|join:meeting,call,group,team,channel,project,event,session,workspace=참여|leave:meeting,call,group,team,channel,project,workspace=나가기|" +
            "leave:comment,review,reply,feedback,note,message,rating=남기기|clear:history,cache,cookies,data,text,search,notification,table,playlist,message,log,filter=지우기|clear:cart=비우기|empty:trash=비우기|" +
            "export:" + Papers + ",data,contact,bookmark,project,table,playlist,password,key,event,transaction,message,query,record,calendar,chart,log,result=내보내기|" +
            "import:" + Papers + ",data,contact,bookmark,project,table,playlist,password,key,event,transaction,message,query,record,calendar,template=가져오기|" +
            "verify:email,email address,account,phone number,payment method,card=인증|verify:address,code,data,password=확인|" +
            "confirm:password,email,email address,order,payment,booking,reservation,appointment,address,change,phone number,account=확인|check:email,connection,status,inbox,network,setting=확인|" +
            "approve:request,order,invoice,report,payment,change,transaction,user,member,post,comment,review=승인|reject:request,order,invoice,report,payment,change,transaction,user,member,post,comment,review,call=거부|" +
            "decline:invitation,request,call,meeting=거절|accept:invitation,request,call,change=수락|accept:cookies=허용|submit:" + Papers + ",review,request,feedback,rating,ticket,order,payment,code,survey,comment,vote," +
            "issue,answer,question=제출|reset:password,connection=재설정|reset:setting,filter,network,device,app,data,timer,account,theme=초기화|renew:subscription,membership,license,certificate=갱신|" +
            "mute:microphone,sound,call,user,channel,notification,video,tab=음소거|unmute:microphone,sound,call,user,channel,notification,video,tab=음소거 해제|" +
            "block:user,member,contact,account,channel,email,message,app,call,guest,cookies=차단|unblock:user,member,contact,account,channel,email,message,app,call,guest,cookies=차단 해제|" +
            "lock:account,file,document,device,app,folder,computer,cell=잠금|unlock:account,file,document,device,app,folder,computer,cell,screen=잠금 해제|" +
            "pin:message,tab,item,comment,post,app,file,folder,note,window,channel=고정|unpin:message,tab,item,comment,post,app,file,folder,note,window,channel=고정 해제|" +
            "test:connection,microphone,sound,camera,printer=테스트|track:order,delivery,shipment,return=조회|find:device,file,contact,friend,user=찾기|write:review,comment,message,reply,post,email,note,description=쓰기|" +
            "read:message,email,review,comment,post,document=읽기|register:device,account,user,product,card=등록|schedule:appointment=잡기|schedule:meeting,delivery,event,backup,call,scan,update=예약|" +
            "generate:report,code,key,image,password,invoice,certificate,link,table,script,description,title,label=생성|process:payment,order,refund=처리|pay:invoice=결제|request:refund,return,delivery=요청|" +
            "review:order,change=검토|apply:coupon,discount,filter,change,setting,theme,template=적용|play:video,song,recording,playlist=재생|record:video,screen,meeting=녹화|record:sound,call=녹음|" +
            "take:photo,picture=찍기|book:flight,seat=예약|book:appointment=잡기|switch:account,language,camera,channel,team,workspace,project,branch,theme=전환|merge:pull request,branch,file,table,cell=병합|" +
            "enter:password,code,name,username,email,email address,phone number,address,title,description,text,message=입력|type:message,text,name=입력|attach:file,photo,image,document,screenshot=첨부|" +
            "insert:image,table,link,photo,picture,video,row,column,page,comment,code,screenshot,file,chart,slide,cell=삽입|duplicate:file,page,project,tab,item,row,column,table,event,slide=복제|" +
            "back up:file,data,photo,folder,project,contact,setting,database=백업|set up:account,device,printer,payment method,email,profile,backup,sync=설정|report:user,post,comment,message,account,review=신고|" +
            "search:file,message,contact,email,project,channel,member,user,setting,photo,document,playlist,product,order=검색");
        private static readonly HashSet<string> OfState = new HashSet<string>("unread open closed pending failed completed installed".Split(' '), StringComparer.Ordinal);
        private static readonly HashSet<string> Openable = new HashSet<string>("tab,window,order,task,ticket,issue,project,session,connection,question,request,pull request".Split(','), StringComparer.OrdinalIgnoreCase);
        private static readonly Regex OrderRx = new Regex(@"^(?<c>turn on|turn off|back up|set up|[a-z]+)\s+(?:(?<d>an?\s+new|(?:your|my|the)\s+new|an?|the|your|my|this|all|new|another)\s+)?(?<x>[a-z-]+(?:\s[a-z]+)?)$", Opt);

        private static string Ordered(string s)
        {
            Match m = OrderRx.Match(s);
            if (!m.Success) return null;
            string x = m.Groups["x"].Value, c = m.Groups["c"].Value.ToLowerInvariant(), d = m.Groups["d"].Value.ToLowerInvariant(), ko, act;
            bool plural = false;
            if (!Things.TryGetValue(x, out ko))
            {
                int last = x.LastIndexOf(' ') + 1;
                x = x.Substring(0, last) + Singular(x.Substring(last));
                if (!Things.TryGetValue(x, out ko)) return null;
                plural = !string.Equals(x, "setting", StringComparison.OrdinalIgnoreCase);
            }
            if (string.Equals(m.Groups["x"].Value, "caption", StringComparison.OrdinalIgnoreCase)) ko = "캡션";
            if (plural && d.Length == 0)
            {
                if (c == "open" && !Openable.Contains(x)) return null;                               // "Open notifications" 는 단추일 수도 있다
                if (OfState.Contains(c)) return Adjectives[c] + " " + ko;                             // "Open tabs" 는 열린 탭, "Failed jobs" 는 실패한 작업
                if (c == "duplicate") return null;                                                   // "Duplicate files" 는 중복된 파일
            }
            if (!Orders.TryGetValue(c + ":" + x, out act) && !Orders.TryGetValue(c + ":*", out act) || act.Length == 0) return null;
            return (d == "all" ? "모든 " : d == "this" ? "이 " : d == "another" ? "다른 " : d == "my" ? "내 " : d.EndsWith("new", StringComparison.Ordinal) ? "새 " : "") + ko + " " + act;
        }

        private static bool EndsInConsonant(string ko)
        {
            char c = ko[ko.Length - 1];
            return c >= '가' && c <= '힣' && (c - '가') % 28 != 0;
        }

        private static readonly Dictionary<string, string> NumberWords = Map("one=1|two=2|three=3|four=4|five=5|six=6|seven=7|eight=8|nine=9|ten=10|eleven=11|twelve=12");

        internal static bool TryTranslate(string source, out string translation)
        {
            translation = null;
            string raw = (source ?? "").Trim();
            if (raw.Length < 4 || raw.Length > 72) return false;
            translation = AllIn(raw);
            if (translation != null) return true;
            char end = raw[raw.Length - 1];
            // 마침표·쉼표로 끝나면 문단의 끝줄일 수 있다("… founded in⏎May 2024."). 이름표로 보지 않는다
            if (end == ',' || end == ';') return false;
            bool sentence = end == '.' && !raw.EndsWith("..", StringComparison.Ordinal) && !DottedAmPm.IsMatch(raw) && !raw.EndsWith(" no.", StringComparison.OrdinalIgnoreCase);
            string s = TextFilters.Normalize(raw);
            string[] t = s.Split(' ');
            if (sentence)
            {
                // 대문자로 시작해 그 자체로 끝나는 짧은 말만 옮긴다("Saved 4 of 12 files.", "Ships on Friday.")
                if (t.Length < 2 || t.Length > 7 || raw[0] < 'A' || raw[0] > 'Z' || !char.IsLower(raw[1])) return false;
                Match count = CountOfRx.Match(s);
                translation = count.Success && count.Groups["v"].Success ? CountOf(count) : VerbWhen(t) ?? Seller(s) ?? Stated(s) ?? Spelled(t);
                return translation != null;
            }
            translation = Seller(s);
            if (translation != null) return true;
            if (t.Length > 9) return false;
            if (t.Length <= 5 && (translation = Titled(s) ?? See(s)) != null) return true;
            if (t.Length <= 7 && end != '?' && (translation = Ordered(s) ?? Stated(s) ?? Spelled(t)) != null) return true;
            bool digit = false;
            for (int i = 0; i < s.Length && !digit; i++) digit = s[i] >= '0' && s[i] <= '9';
            if (!digit)
            {
                // 숫자가 없는 것은 "Updated yesterday" 꼴뿐이다
                if (t.Length < 2 || !EndsWithWhenWord(t[t.Length - 1])) return false;
                translation = VerbWhen(t);
                return translation != null;
            }
            translation = Counted(t) ?? Timed(s, t) ?? Priced(s) ?? Placed(s);
            return translation != null;
        }

        // 수를 낱말로 적은 것: "Two jobs waiting" → "작업 2개 대기 중", "One person found this helpful"
        private static string Spelled(string[] t)
        {
            string n;
            if (t.Length < 3 || !NumberWords.TryGetValue(t[0], out n)) return null;
            var d = (string[])t.Clone();
            d[0] = n;
            string s = string.Join(" ", d);
            return Counted(d) ?? Timed(s, d) ?? Placed(s);
        }

        // 온라인 상점: "Ships from Seoul" → "Seoul에서 발송", "Sold by Acme Corp" → "판매자: Acme Corp"
        private static readonly Regex SellerRx = new Regex(@"^(?:(?<ship>ships\s+from)(?<both>\s+and\s+sold\s+by)?|sold\s+by)\s*:?\s*(?!(?:each|weight|volume|auction|owner|(?:the\s+)?(?:pound|piece|yard|foot|unit|case|pair|dozen))$)(?<who>(?-i:[A-Z])[^\s]*(?:\s+[^\s]+){0,4})$", Opt);
        private static string Seller(string s)
        {
            Match m = SellerRx.Match(s);
            if (!m.Success) return null;
            string who = m.Groups["who"].Value, when = When(who);
            if (string.Equals(who, "warehouse", StringComparison.OrdinalIgnoreCase)) who = "창고";
            if (when != null) return m.Groups["ship"].Success && !m.Groups["both"].Success ? when + "부터 발송" : null; // "Ships from May 3"
            return !m.Groups["ship"].Success ? "판매자: " + who : who + (m.Groups["both"].Success ? "에서 발송 및 판매" : "에서 발송");
        }

        private static bool EndsWithWhenWord(string last)
        {
            string w = last.ToLowerInvariant();
            return w == "ago" || w == "now" || w == "week" || w == "month" || w == "year" || w == "night" || WhenWords.ContainsKey(w);
        }

        // ---- 수 ----

        // "1.2K" → "1.2천", "12K" → "1.2만", "1.2M" → "120만", "3.4B" → "34억". 줄임말이 없으면 그대로 둔다
        internal static string Amount(string number, string scale)
        {
            if (string.IsNullOrEmpty(scale)) return number;
            decimal v;
            if (!decimal.TryParse(number.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v)) return number + scale;
            char c = char.ToUpperInvariant(scale[0]);
            v *= c == 'K' ? 1000m : c == 'M' ? 1000000m : 1000000000m;
            if (v >= 100000000m) return Short(v / 100000000m) + "억";
            if (v >= 10000m) return Short(v / 10000m) + "만";
            if (v >= 1000m) return Short(v / 1000m) + "천";
            return Short(v);
        }

        private static string Short(decimal v)
        {
            return v.ToString(v >= 100m ? "#,0.#" : "0.##", CultureInfo.InvariantCulture);
        }

        private static bool Is(string[] t, int i, string word)
        {
            return i < t.Length && string.Equals(t[i], word, StringComparison.OrdinalIgnoreCase);
        }

        private static string Join(string[] t, int from)
        {
            return string.Join(" ", t, from, t.Length - from);
        }

        private static string Singular(string word)
        {
            string w = word.ToLowerInvariant();
            if (w == "people") return "person";
            if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 4) return w.Substring(0, w.Length - 3) + "y";
            if (w.EndsWith("ches", StringComparison.Ordinal) || w.EndsWith("sses", StringComparison.Ordinal)) return w.Substring(0, w.Length - 2);
            return w.EndsWith("s", StringComparison.Ordinal) && !w.EndsWith("ss", StringComparison.Ordinal) ? w.Substring(0, w.Length - 1) : w;
        }

        private static bool ReadAmount(string[] t, ref int i, out string amount, out string tail, out bool fourK)
        {
            amount = null; tail = ""; fourK = false;
            string head = "";
            int at = i;
            if (Is(t, at, "over")) { tail = " 이상"; at++; }
            else if (Is(t, at, "more") && Is(t, at + 1, "than")) { tail = " 이상"; at += 2; }
            else if (Is(t, at, "about") || Is(t, at, "around")) { head = "약 "; at++; }
            else if (Is(t, at, "up") && Is(t, at + 1, "to")) { head = "최대 "; at += 2; }
            if (at >= t.Length) return false;
            Match m = AmountToken.Match(t[at]);
            if (!m.Success) return false;
            string n = m.Groups["n"].Value, k = m.Groups["k"].Value;
            fourK = k.Length > 0 && "Kk".IndexOf(k[0]) >= 0 && (n == "2" || n == "4" || n == "5" || n == "8");      // "4K videos" 는 화질이다
            amount = head + Amount(n, k);
            if (m.Groups["p"].Success) tail = " 이상";
            i = at + 1;
            return true;
        }

        // "3 new messages", "12 files selected", "Deleted 5 items", "View all 12 comments", "Only 3 left in stock", "and 5 more"
        private static string Counted(string[] t)
        {
            if (t.Length < 2) return null;
            if (t.Length == 2 && Is(t, 1, "more") && Regex.IsMatch(t[0], @"^\+\d+$")) return "외 " + t[0].Substring(1) + "개";
            int i = 0;
            bool all = false, only = false, and = false;
            string verb = null;
            if (Is(t, 0, "only")) { only = true; i = 1; }
            else if (Is(t, 0, "and") || Is(t, 0, "plus")) { and = true; i = 1; }
            else if (Commands.TryGetValue(t[0], out verb) || Running.TryGetValue(t[0], out verb) || (PastFirst.Contains(t[0]) && States.TryGetValue(t[0], out verb)))
            {
                i = 1;
                if (Is(t, i, "all")) { all = true; i++; }
            }
            string n, tail;
            bool fourK;
            if (!ReadAmount(t, ref i, out n, out tail, out fourK)) return null;
            if (and)
            {
                if (i != t.Length - 1) return null;
                return Is(t, i, "more") ? "외 " + n + "개" : Is(t, i, "others") ? "외 " + n + "명" : null;
            }

            // 재고
            string stock = Join(t, i).ToLowerInvariant();
            if (stock == "left in stock") return "재고 " + n + "개" + (only ? "만" : "") + " 남음";
            if (stock == "in stock" && !only && verb == null) return "재고 " + n + "개";

            bool more = false;
            if (Is(t, i, "more")) { more = true; i++; }
            if (i >= t.Length)
            {
                if (more) return n + "개 더" + (verb != null ? " " + verb : "");
                return all && verb != null ? n + "개 모두 " + verb : null;
            }
            if (fourK && (Singular(t[i]) == "video" || Singular(t[i]) == "photo" || Singular(t[i]) == "image" || Singular(t[i]) == "picture")) return null;

            string format, adjective = null, state = null;
            if (i + 1 < t.Length && Adjectives.TryGetValue(t[i], out adjective)) i++;
            int used = 1;
            if (i + 1 < t.Length && Units.TryGetValue(t[i] + " " + Singular(t[i + 1]), out format)) used = 2;
            else if (!Units.TryGetValue(Singular(t[i]), out format))
            {
                bool leftNext = i + 2 == t.Length && (Is(t, i + 1, "left") || Is(t, i + 1, "remaining"));
                if (leftNext && UnitsLeft.TryGetValue(Singular(t[i]), out format)) { }
                else
                {
                    if (i != t.Length - 1 || adjective != null || verb != null || more) return null;
                    if (only) return Is(t, i, "left") || Is(t, i, "remaining") ? n + "개만 남음" : null;
                    return Alone.TryGetValue(t[i], out format) ? string.Format(CultureInfo.InvariantCulture, format, n) + tail : null;
                }
            }
            i += used;
            if (i < t.Length && (i != t.Length - 1 || verb != null || !States.TryGetValue(t[i], out state))) return null;
            if (state == "없음" && format.IndexOf("{0}명", StringComparison.Ordinal) >= 0) return null;       // "3 people missing" 은 실종
            if (only && state != "남음") return null;
            // 꾸미는 말은 이름이 앞에 오는 꼴에만 붙인다("새 메시지 3개"). "{0}페이지" 앞에는 '다른'만 어울린다
            if (adjective != null && format[0] == '{' && adjective != "다른") return null;
            string body = (adjective != null ? adjective + " " : "") + string.Format(CultureInfo.InvariantCulture, format, n) + tail + (only ? "만" : "");
            if (more) body += " 더";
            if (all) body += " 모두";
            if (state != null) body += " " + state;
            if (verb != null) body += " " + verb;
            return body;
        }

        // ---- 시간 ----

        private static string UnitKo(string u)
        {
            string w = u.ToLowerInvariant();
            if (w.StartsWith("mo", StringComparison.Ordinal)) return "개월";
            switch (w[0])
            {
                case 's': return "초";
                case 'm': return "분";
                case 'h': return "시간";
                case 'd': return "일";
                case 'w': return "주";
                default: return "년";
            }
        }

        // "about 2 hours" → "약 2시간", "1h 20m" → "1시간 20분". 한 글자 단위(5m)는 뒤에 ago·left 가 있을 때만 받는다
        private static string Span(string s, bool shortUnits)
        {
            Match m = SpanRx.Match(s);
            if (!m.Success) return null;
            string u = m.Groups["u"].Value, n = m.Groups["n"].Value;
            if (u.Length == 1 && (!shortUnits || !char.IsDigit(n[0]))) return null;
            string ko = (char.IsDigit(n[0]) ? n : "1") + UnitKo(u);
            if (m.Groups["n2"].Success) ko += " " + m.Groups["n2"].Value + UnitKo(m.Groups["u2"].Value);
            switch (m.Groups["pre"].Value.ToLowerInvariant())
            {
                case "": return ko;
                case "almost": case "nearly": return "거의 " + ko;
                case "over": case "more than": return ko + " 이상";
                case "less than": case "under": return ko + " 미만";
                case "at least": return "최소 " + ko;
                case "up to": return "최대 " + ko;
                default: return "약 " + ko;
            }
        }

        private static string Ago(string span)
        {
            string ko = Span(span, true);
            if (ko == null) return null;
            return ko.EndsWith("미만", StringComparison.Ordinal) ? "방금 전" : ko + " 전";
        }

        private static string Timed(string s, string[] t)
        {
            string ko;
            Match m = LeftRx.Match(s);
            if (m.Success && (ko = Span(m.Groups["d"].Value, true)) != null) return ko + (m.Groups["only"].Success ? "만 남음" : " 남음");
            m = AgoRx.Match(s);
            if (m.Success && (ko = Ago(m.Groups["d"].Value)) != null) return ko;
            m = InRx.Match(s);
            if (m.Success && (ko = Span(m.Groups["d"].Value, false)) != null) return ko + " 후";
            m = ReadRx.Match(s);
            if (m.Success) return "읽는 데 " + m.Groups["n"].Value + "분";
            m = LastRx.Match(s);
            if (m.Success && (ko = Span(m.Groups["d"].Value, false)) != null)
            {
                string w = m.Groups["w"].Value.ToLowerInvariant();
                return (w == "next" ? "앞으로 " : w == "first" ? "처음 " : w == "previous" ? "이전 " : "지난 ") + ko;
            }
            m = TrialRx.Match(s);
            if (m.Success) return m.Groups["d"].Value + UnitKo(m.Groups["u"].Value) + (m.Groups["free"].Success ? " 무료" : "") + " 체험";
            m = DoForRx.Match(s);
            if (m.Success && (ko = Span(m.Groups["d"].Value, false)) != null) return ko + " 동안 " + DoFor[m.Groups["v"].Value];
            m = NamedSpanRx.Match(s);
            if (m.Success && (ko = Span(m.Groups["d"].Value, true)) != null)
            {
                string k = m.Groups["k"].Value.ToLowerInvariant();
                return (k.StartsWith("elapsed", StringComparison.Ordinal) ? "경과 시간: " : k.StartsWith("total", StringComparison.Ordinal) ? "총 시간: "
                    : k == "estimated time" || k == "eta" ? "예상 시간: " : "남은 시간: ") + ko;
            }
            m = ClockRangeRx.Match(s);
            if (m.Success)
            {
                string from = Clock(m.Groups["a"].Value), to = Clock(m.Groups["b"].Value);
                if (from != null && to != null) return from + " ~ " + to;
            }
            if (char.IsDigit(s[0]) && (ko = Span(s, false)) != null) return ko;
            return When(s) ?? VerbWhen(t);
        }

        private static string Clock(string s)
        {
            Match m = ClockRx.Match(s.Trim());
            if (!m.Success) return null;
            string ap = m.Groups["ap"].Value, minutes = m.Groups["mi"].Value;
            if (minutes.Length == 0 && ap.Length == 0) return null;
            int h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
            if (h > 23 || (ap.Length > 0 && (h < 1 || h > 12))) return null;
            string body = minutes.Length > 0 ? m.Groups["h"].Value + minutes : h.ToString(CultureInfo.InvariantCulture) + "시";
            return ap.Length == 0 ? body : (ap[0] == 'a' || ap[0] == 'A' ? "오전 " : "오후 ") + body;
        }

        // 때를 나타내는 말: "3 days ago", "yesterday", "Today at 3:30 PM", "May 3, 2024", "in 3 days"
        private static string When(string s)
        {
            string ko;
            if (WhenWords.TryGetValue(s, out ko)) return ko;
            Match m = AgoRx.Match(s);
            if (m.Success) return Ago(m.Groups["d"].Value);
            m = InRx.Match(s);
            if (m.Success) return (ko = Span(m.Groups["d"].Value, false)) == null ? null : ko + " 후";
            m = DayAtRx.Match(s);
            if (m.Success) return (ko = Clock(m.Groups["t"].Value)) == null ? null : WhenWords[m.Groups["day"].Value] + " " + ko;
            ko = Date(s);
            if (ko != null) return ko;
            m = DateRange.Match(s);
            if (!m.Success) return null;
            string a = Date(m.Groups["a"].Value), b = Date(m.Groups["b"].Value);
            return a == null || b == null ? null : a + " ~ " + b;
        }

        private const string MonthKeys = "janfebmaraprmayjunjulaugsepoctnovdec";
        private static string MonthKo(string m)
        {
            return (MonthKeys.IndexOf(m.Substring(0, 3).ToLowerInvariant(), StringComparison.Ordinal) / 3 + 1).ToString(CultureInfo.InvariantCulture) + "월";
        }

        // 달력의 머리: "Sun 5" → "5일 일요일"
        private static readonly Regex WeekdayDay = new Regex(@"^(?<w>mon|tue|wed|thu|fri|sat|sun)\.?\s+(?<d>[1-9]|[12]\d|3[01])$", Opt);

        private static string Date(string s)
        {
            Match m = WeekdayDay.Match(s);
            if (m.Success) return m.Groups["d"].Value + "일 " + "월화수목금토일"["motuwethfrsasu".IndexOf(m.Groups["w"].Value.Substring(0, 2).ToLowerInvariant(), StringComparison.Ordinal) / 2] + "요일";
            m = MonthFirst.Match(s);
            if (!m.Success) m = DayFirst.Match(s);
            if (m.Success)
            {
                string ko = (m.Groups["y"].Success ? m.Groups["y"].Value + "년 " : "") + MonthKo(m.Groups["m"].Value) + " " +
                    int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture) + "일";
                if (m.Groups["w"].Success) ko += " " + "월화수목금토일"["motuwethfrsasu".IndexOf(m.Groups["w"].Value.Substring(0, 2).ToLowerInvariant(), StringComparison.Ordinal) / 2] + "요일";
                if (m.Groups["t"].Success)
                {
                    string clock = Clock(m.Groups["t"].Value);
                    if (clock == null) return null;
                    ko += " " + clock;
                }
                return ko;
            }
            m = MonthYear.Match(s);
            if (m.Success) return m.Groups["y"].Value + "년 " + MonthKo(m.Groups["m"].Value);
            m = DayRange.Match(s);
            if (!m.Success) return null;
            return (m.Groups["y"].Success ? m.Groups["y"].Value + "년 " : "") + MonthKo(m.Groups["m"].Value) + " " + m.Groups["d"].Value.TrimStart('0') + "~" + m.Groups["e"].Value.TrimStart('0') + "일";
        }

        // "Posted on May 3" → "5월 3일 게시됨", "Expires in 3 days" → "3일 후 만료", "Member since 2020" → "2020년 가입"
        private static string VerbWhen(string[] t)
        {
            int i = 0;
            bool last = false, first = false;
            if ((Is(t, 0, "last") || Is(t, 0, "first") || Is(t, 0, "originally")) && t.Length > 2) { last = Is(t, 0, "last"); first = !last; i = 1; }
            string verb, word = t[i].TrimEnd(':');
            if (string.Equals(word, "member", StringComparison.OrdinalIgnoreCase) && Is(t, i + 1, "since")) { verb = "가입"; i++; }
            else if (string.Equals(word, "try", StringComparison.OrdinalIgnoreCase) && Is(t, i + 1, "again")) { verb = "다시 시도"; i += 2; }
            else if (string.Equals(word, "resend", StringComparison.OrdinalIgnoreCase)) { verb = Is(t, i + 1, "code") ? "코드 다시 보내기" : "다시 보내기"; i += Is(t, i + 1, "code") ? 2 : 1; }
            else if ((string.Equals(word, "valid", StringComparison.OrdinalIgnoreCase)) && (Is(t, i + 1, "until") || Is(t, i + 1, "through")))
            {
                string until = i + 2 < t.Length ? When(Join(t, i + 2)) : null;
                return until == null ? null : until + "까지 유효";
            }
            else if (WhenVerbs.TryGetValue(word, out verb)) i++;
            else return null;
            if (i >= t.Length) return null;
            if (last && verb == "읽음") verb = "접속";                                                   // Last seen
            if (first) verb = "처음 " + (verb == "읽음" ? "발견" : verb);                                // First seen
            if (string.Equals(word, "checked", StringComparison.OrdinalIgnoreCase) && Is(t, i, "in")) return null;      // "Checked in yesterday" 는 체크인
            string rest = Join(t, i), when = When(rest);
            string day;
            if (verb == "닫힘" && Is(t, i, "on") && WhenWords.TryGetValue(Join(t, i + 1), out day)) return day + " 휴무"; // "Closed on Sunday"
            Match took = InRx.Match(rest);
            if (when != null && took.Success && !IsAhead(word)) return Span(took.Groups["d"].Value, false) + " 만에 " + verb; // "Completed in 3 minutes" 는 3분 뒤가 아니라 3분 걸렸다는 말
            if (when == null && i + 1 < t.Length && (Is(t, i, "on") || Is(t, i, "at") || Is(t, i, "in") || (Is(t, i, "since") && verb == "가입") || Is(t, i, "by")))
            {
                string after = Join(t, i + 1);
                when = When(after);
                if (when == null && Is(t, i, "at")) when = Clock(after);
                if (when == null && (Is(t, i, "in") || Is(t, i, "since")) && YearOnly.IsMatch(after))
                {
                    // 해만 있으면 건물·책·노래 이야기일 때가 많다: "Built in 1990" 은 "빌드됨"이 아니라 "건축"
                    string byYear;
                    if (string.Equals(word, "seen", StringComparison.OrdinalIgnoreCase)) return null;
                    if (YearVerbs.TryGetValue(word, out byYear)) verb = (first ? "처음 " : "") + byYear;
                    when = after + "년";
                }
            }
            if (when != null && verb == "닫힘" && (when.EndsWith("요일", StringComparison.Ordinal) || when == "오늘" || when == "내일" || when == "다음 주")) verb = "휴무";   // "Closed Sunday", "Closed today". "Closed this week" 는 이번 주에 닫은 이슈·티켓일 때가 많다
            if (when == "지금" && verb == "닫힘") verb = "영업 종료";                              // "Closed now"
            if (when != null && Is(t, i, "by") && !IsAhead(word))                                    // "Delivered by May 3" 은 이미 끝났다는 말이 아니다 → "5월 3일까지 배송"
            {
                if (first || last || !(verb.EndsWith("됨", StringComparison.Ordinal) || verb.EndsWith("함", StringComparison.Ordinal))) return null;
                verb = verb.Substring(0, verb.Length - 1);
            }
            if (when != null && Is(t, i, "by") && verb != "마감") when += "까지";                    // "Arrives by Friday"
            return when == null ? null : when + " " + verb;
        }

        // 앞으로 일어날 일을 말하는가("Ships in 2 days", "Retrying in 5 seconds")
        private static bool IsAhead(string verb)
        {
            string v = verb.ToLowerInvariant();
            return v.EndsWith("s", StringComparison.Ordinal) || v.EndsWith("ing", StringComparison.Ordinal) || v == "due" || v == "retry" || v == "try" || v == "resend" || v == "scheduled";
        }

        // ---- 값 ----

        private static string PerKo(string u)
        {
            switch (u.ToLowerInvariant())
            {
                case "month": case "mo": return "월 ";
                case "year": case "yr": return "연 ";
                case "week": case "wk": return "주 ";
                case "day": return "하루 ";
                case "hour": case "hr": return "시간당 ";
                case "night": return "1박 ";
                case "person": return "1인당 ";
                case "item": case "unit": case "piece": return "개당 ";
                default: return "사용자당 ";
            }
        }

        private static string Priced(string s)
        {
            Match m = EachRx.Match(s);
            if (m.Success) return "개당 " + m.Groups["p"].Value;
            m = PerRx.Match(s);
            if (m.Success)
            {
                string b = m.Groups["b"].Value.ToLowerInvariant();
                return PerKo(m.Groups["u1"].Value) + (m.Groups["u2"].Success ? PerKo(m.Groups["u2"].Value) : "") + m.Groups["p"].Value +
                    (b.Length == 0 ? "" : b == "monthly" ? " (월간 결제)" : " (연간 결제)");
            }
            m = FromRx.Match(s);
            if (m.Success)
            {
                string per = m.Groups["u1"].Success ? PerKo(m.Groups["u1"].Value) + (m.Groups["u2"].Success ? PerKo(m.Groups["u2"].Value) : "") : "";
                return string.Equals(m.Groups["w"].Value, "as low as", StringComparison.OrdinalIgnoreCase) ? "최저 " + per + m.Groups["p"].Value : per + m.Groups["p"].Value + "부터";
            }
            m = OffRx.Match(s);
            if (m.Success && (m.Groups["off"].Success || (m.Groups["save"].Success && !Regex.IsMatch(m.Groups["save"].Value, "^(?:get|take)$", Opt))))
            {
                bool extra = s.IndexOf("extra", StringComparison.OrdinalIgnoreCase) >= 0;
                return (m.Groups["up"].Success ? "최대 " : "") + (extra ? "추가 " : "") + m.Groups["v"].Value.Replace(" ", "") + " 할인";
            }
            return null;
        }

        // ---- 도면·문서의 표제 ----

        private static string Titled(string s)
        {
            Match m = SectionRx.Match(s);
            if (m.Success)
            {
                string a = m.Groups["a"].Value, k = m.Groups["k"].Value.ToLowerInvariant();
                if (!char.IsUpper(a[0]) && !char.IsDigit(a[0])) return null;
                if (k == "detail") return m.Groups["b"].Success ? null : "상세 " + a;
                if (!m.Groups["b"].Success) return null;                                             // "Section 3" 은 문서의 절
                string mark = a + "-" + a + m.Groups["q"].Value;
                return k == "view" ? mark + " 보기" : (k.StartsWith("typical", StringComparison.Ordinal) ? "표준 단면 " : "단면 ") + mark;
            }
            m = RevisionRx.Match(s);
            if (m.Success) return char.IsLower(m.Groups["n"].Value[0]) ? null : "개정 " + m.Groups["n"].Value;
            m = RatioRx.Match(s);
            if (m.Success) return (m.Groups["k"].Value.StartsWith("sc", StringComparison.OrdinalIgnoreCase) ? "축척 " : "경사 ") + m.Groups["r"].Value;
            m = NumberOfRx.Match(s);
            if (m.Success) return NumberNames[m.Groups["k"].Value] + (m.Groups["v"].Success ? " " + m.Groups["v"].Value : "");
            string who;
            m = ByRx.Match(s);
            if (m.Success && ByNames.TryGetValue(m.Groups["k"].Value, out who)) return who + ": " + m.Groups["who"].Value;
            m = BusinessRx.Match(s);
            if (m.Success)
                return "영업일 기준 " + m.Groups["a"].Value + (m.Groups["b"].Success ? "~" + m.Groups["b"].Value : "") + "일" + (m.Groups["in"].Success ? " 이내" : "");
            return null;
        }

        // "SEE DETAIL A" → "상세 A 참조", "Refer to drawing no. S-201" → "도면 번호 S-201 참조", "See section 3.2" → "3.2절 참조"
        private static string See(string s)
        {
            Match m = SeeRx.Match(s);
            if (!m.Success) return null;
            string x = m.Groups["x"].Value, ko = Titled(x);
            if (ko == null && (m = NoteRx.Match(x)).Success) ko = "주 " + m.Groups["n"].Value;
            if (ko == null && (m = NumberedRx.Match(x)).Success && m.Groups["k"].Value.StartsWith("s", StringComparison.OrdinalIgnoreCase)) ko = m.Groups["n"].Value + "절";
            return ko == null ? null : ko + " 참조";
        }

        // 도면의 일반 사항: "ALL DIMENSIONS ARE IN MILLIMETERS UNLESS OTHERWISE NOTED" → "모든 치수의 단위는 mm (별도 표기 제외)"
        private static string AllIn(string s)
        {
            Match m = AllInRx.Match(s);
            if (!m.Success) return null;
            string k = m.Groups["k"].Value.ToLowerInvariant(), u = m.Groups["u"].Value.ToLowerInvariant();
            return m.Groups["no"].Value + "모든 " + (k == "dimensions" ? "치수의" : k == "elevations" ? "표고의" : "수심의") + " 단위는 " +
                (u[0] == 'c' ? "cm" : u == "mm" || u.StartsWith("mi", StringComparison.Ordinal) ? "mm" : "m") + (m.Groups["ex"].Success ? " (별도 표기 제외)" : "");
        }

        // ---- 도면·계산서의 용어와 값 ----

        private static readonly HashSet<string> UnitWords = new HashSet<string>(
            "m mm cm km kn mn n kpa mpa gpa pa t kg g ton tons tonf tf kgf deg s sec ea".Split(' '), StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> SymbolWords = new HashSet<string>(
            "el dl msl l b h w d r c hs tp ts hmax tmax phi fs fck fy x".Split(' '), StringComparer.OrdinalIgnoreCase);
        // 뜻이 여럿이라 용어집에 넣지 않은 말. 뒤에 단위가 붙은 값이 올 때만 쓴다
        private static readonly Dictionary<string, string> Measures = Map(
            "settlement=침하량|cover=피복두께|cohesion=점착력|draft=흘수|design depth=설계수심|freeboard=여유고|design load=설계하중|crane load=크레인 하중|crown height=마루높이|" +
            "length=길이|total length=총 길이|width=폭|height=높이|thickness=두께|depth=깊이|diameter=지름|radius=반지름|distance=거리|spacing=간격|elevation=표고|area=면적|volume=부피|" +
            "weight=무게|quantity=수량|water depth=수심|water level=수위|tide=조위|wind speed=풍속|current speed=유속|flow rate=유량");
        private static readonly Regex AgainstRx = new Regex(@"^(?:factor\s+of\s+safety|safety\s+factor)\s+against\s+(?<k>[a-z]+(?:\s+(?:slip|failure))?)(?:\s+and\s+(?<k2>[a-z]+(?:\s+(?:slip|failure))?))?$", Opt);
        private static readonly Dictionary<string, string> Failures = Map("sliding=활동|overturning=전도|circular slip=원호활동|circular failure=원호활동|slope failure=사면활동|uplift=부상|piping=파이핑|liquefaction=액상화");

        private static readonly HashSet<string> Compass = new HashSet<string>("NE NW SE SW NNE ENE ESE SSE SSW WSW WNW NNW".Split(' '), StringComparer.Ordinal);

        internal static string MeasureName(string name, string value, bool unit)
        {
            string ko;
            if (string.Equals(name, "n-value", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "n value", StringComparison.OrdinalIgnoreCase)) return "N값";
            Match m = AgainstRx.Match(name);
            if (m.Success && Failures.TryGetValue(m.Groups["k"].Value, out ko))
            {
                string other = null;
                if (!m.Groups["k2"].Success || Failures.TryGetValue(m.Groups["k2"].Value, out other)) return ko + (other == null ? "" : "·" + other) + " 안전율";
            }
            if (!unit || !Measures.TryGetValue(name, out ko)) return null;
            if (ko == "유속" && (value.IndexOf("km/h", StringComparison.OrdinalIgnoreCase) >= 0 || value.IndexOf("mph", StringComparison.OrdinalIgnoreCase) >= 0)) return null;      // 차·내비게이션의 현재 속도
            // "Volume 1.2M" 은 거래량이다. 부피 단위가 있을 때만 '부피'로 본다
            return ko != "부피" || value.IndexOf("m3", StringComparison.OrdinalIgnoreCase) >= 0 || value.IndexOf("m³", StringComparison.OrdinalIgnoreCase) >= 0 || value.IndexOf('㎥') >= 0 ? ko : null;
        }

        // "SURCHARGE LOAD 10 kN/m2" → 이름 "SURCHARGE LOAD", 값 " 10 kN/m2". 값 = 수·단위·기호로만 된 끝부분("(L=20 m, B=15 m)", " T = 12.0 s")
        internal static bool SplitValue(string s, out string name, out string value, out bool unit)
        {
            name = value = null;
            unit = false;
            bool any = false;
            int cut = s.Length;
            while (cut > 0)
            {
                int start = s.LastIndexOf(' ', cut - 1) + 1;
                bool digit, measured;
                if (start == 0 || !IsSpec(s.Substring(start, cut - start), out digit, out measured)) break;
                any |= digit;
                unit |= measured;
                cut = start - 1;
            }
            if (!any || cut < 3 || cut >= s.Length) return false;
            name = s.Substring(0, cut).TrimEnd(' ', ':', '=', ',');
            value = s.Substring(name.Length);
            return name.Length >= 3;
        }

        // 도면의 일반 사항: "3. Concrete cover shall be at least 80 mm." → 번호 "3. ", 이름 "Concrete cover", 값 "80 mm", 끝말 " 이상"
        private static readonly Regex ShallRx = new Regex(@"^(?<no>\(?\d{1,2}[.)]\s+)?(?:the\s+)?(?<name>[a-z][a-z' -]{2,60}?)\s+(?:shall|must)\s+(?:be\s+(?:(?<min>at\s+least|not\s+less\s+than|(?:a\s+)?minimum(?:\s+of)?)\s+|(?<max>at\s+most|not\s+more\s+than|(?:a\s+)?maximum(?:\s+of)?)\s+)?|(?<min>not\s+be\s+less\s+than)\s+|(?<max>not\s+(?:be\s+(?:more|greater)\s+than|exceed))\s+)(?<v>\S*\d\S*(?:\s+\S+){0,2}?)(?:\s+(?:(?<min>min(?:imum|\.)?|or\s+(?:more|greater))|(?<max>max(?:imum|\.)?|or\s+less)))?\.?$", Opt);

        internal static bool SplitRule(string s, out string number, out string name, out string value, out string tail)
        {
            number = name = value = tail = null;
            Match m = ShallRx.Match(s);
            if (!m.Success) return false;
            value = m.Groups["v"].Value.TrimEnd('.', ',');
            foreach (string token in value.Split(' '))
            {
                bool digit, unit;
                if (token.Length == 0 || !IsSpec(token, out digit, out unit)) return false;
            }
            number = m.Groups["no"].Value;
            name = m.Groups["name"].Value;
            tail = m.Groups["min"].Success ? " 이상" : m.Groups["max"].Success ? " 이하" : "";
            return true;
        }

        private static bool IsSpec(string token, out bool digit, out bool unit)
        {
            digit = unit = false;
            if (Compass.Contains(token)) return digit = true;                                        // "WAVE DIRECTION SSW"
            for (int i = 0; i < token.Length && !digit; i++) digit = token[i] >= '0' && token[i] <= '9';
            for (int i = 0; i < token.Length; )
            {
                char c = token[i];
                if (!IsLatin(c))
                {
                    if (!(c >= '0' && c <= '9') && ".,:=+-−±–~×@φØΦ°%²³·/()'\"#<>≤≥*㎡㎥".IndexOf(c) < 0) return false;
                    if (c == '°' || c == '㎡' || c == '㎥') unit = true;
                    i++;
                    continue;
                }
                int from = i;
                while (i < token.Length && IsLatin(token[i])) i++;
                string word = token.Substring(from, i - from);
                if (UnitWords.Contains(word)) unit = true;
                else if (!SymbolWords.Contains(word) && (!digit || word.Length > 3 || IsOrdinal(word))) return false;
            }
            return true;
        }

        private static bool IsLatin(char c)
        {
            return c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z';
        }

        private static bool IsOrdinal(string word)
        {
            string w = word.ToLowerInvariant();
            return w == "st" || w == "nd" || w == "rd" || w == "th";
        }

        // ---- 자리·비율 ----

        private static string Placed(string s)
        {
            Match m = SizeOfRx.Match(s);
            if (m.Success)
            {
                string st = m.Groups["st"].Value.ToLowerInvariant();
                // "8GB/256GB"(메모리/저장 공간), "12 MB / 3 MB"(받은 양/보낸 양)는 '얼마 중 얼마'가 아니다. 그대로 둬도 읽힌다
                if (st.Length == 0 && s.IndexOf('/') > 0) return s;
                return m.Groups["b"].Value + " 중 " + m.Groups["a"].Value + (st == "used" ? " 사용" : st.Length > 0 ? " 사용 가능" : "");
            }
            m = OutOfRx.Match(s);
            if (m.Success)
            {
                string b = m.Groups["b"].Value;
                return b == "5" || b == "10" || b == "100" ? b + "점 만점에 " + m.Groups["a"].Value + "점" : m.Groups["star"].Success ? null : b + "개 중 " + m.Groups["a"].Value + "개";
            }
            string noun;
            m = PlaceOfRx.Match(s);
            if (m.Success && PlaceNouns.TryGetValue(m.Groups["k"].Value, out noun))
            {
                string ratio = m.Groups["a"].Value + " / " + m.Groups["b"].Value;
                return noun == "일차" || noun == "주차" ? ratio + " " + noun : noun + " " + ratio;
            }
            m = RangeOfRx.Match(s);
            if (m.Success)
            {
                string u = m.Groups["u"].Value, format = null;
                if (u.Length > 0 && !Units.TryGetValue(Singular(u), out format)) return null;
                string total = (m.Groups["about"].Success ? "약 " : "") + m.Groups["c"].Value;
                return (format == null ? total + "개" : string.Format(CultureInfo.InvariantCulture, format, total)) + " 중 " + m.Groups["a"].Value + "~" + m.Groups["b"].Value;
            }
            m = CountOfRx.Match(s);
            if (m.Success) return CountOf(m);
            m = HelpfulRx.Match(s);
            if (m.Success)
                return m.Groups["b"].Value + "명" + (m.Groups["a"].Success ? " 중 " + m.Groups["a"].Value + "명" : "") + "이 도움이 되었다고 함";
            m = NumberedRx.Match(s);
            if (m.Success)
            {
                string n = m.Groups["n"].Value;
                switch (m.Groups["k"].Value.ToLowerInvariant())
                {
                    case "section": return n + "절";
                    case "line": return n.IndexOf('.') >= 0 ? null : "줄 " + n;
                    case "week": return n.IndexOf('.') >= 0 ? null : n + "주 차";
                    case "top": return n.IndexOf('.') >= 0 ? null : "상위 " + n;
                    default: return n.IndexOf('.') >= 0 ? null : n + "부";
                }
            }
            m = LineColumnRx.Match(s);
            if (m.Success) return "줄 " + m.Groups["a"].Value + ", 열 " + m.Groups["b"].Value;
            m = ByPeopleRx.Match(s);
            if (m.Success)
            {
                string who = Amount(m.Groups["n"].Value, m.Groups["k"].Value) + "명이 ";
                switch (m.Groups["v"].Value.ToLowerInvariant())
                {
                    case "liked": return who + "좋아함";
                    case "viewed": return who + "봄";
                    case "followed": return who + "팔로우함";
                    case "used": return m.Groups["w"].Success ? who + "사용함" : Amount(m.Groups["n"].Value, m.Groups["k"].Value) + "곳에서 사용"; // GitHub 의 "Used by 214k" 는 저장소 수
                    case "shared": return who + "공유함";
                    default: return who + "읽음";
                }
            }
            return null;
        }

        // "3 of 12 files copied" → "파일 12개 중 3개 복사됨", "Copying 3 of 12 files" → "파일 복사 중 (3/12)"
        private static string CountOf(Match m)
        {
            string a = m.Groups["a"].Value, b = m.Groups["b"].Value, first = m.Groups["v"].Value, unit = m.Groups["u"].Value, last = m.Groups["st"].Value;
            string format = null, state = null, running;
            if (unit.Length > 0 && !Units.TryGetValue(Singular(unit), out format) && (last.Length > 0 || !States.TryGetValue(unit, out state))) return null;
            if (last.Length > 0 && !States.TryGetValue(last, out state)) return null;
            if (first.Length > 0)
            {
                if (state != null) return null;
                if (Running.TryGetValue(first, out running))
                {
                    string noun = format == null ? "" : format.Substring(0, format.IndexOf('{')).Trim();
                    if (format == null || noun.Length > 0) return (noun.Length > 0 ? noun + " " : "") + running + " (" + a + "/" + b + ")";
                    state = running;
                }
                else if (string.Equals(first, "showing", StringComparison.OrdinalIgnoreCase)) state = "표시";
                else if (!PastFirst.Contains(first) || !States.TryGetValue(first, out state)) return null;
            }
            if (format == null && state == null) return null;
            if (format == null) format = "{0}개";
            return string.Format(CultureInfo.InvariantCulture, format, b) + " 중 " + a + format.Substring(format.IndexOf('}') + 1) + (state == null ? "" : " " + state);
        }

        // 수 앞에 이름표로 쓰인 상태("Open: 3" → 열림). 모르는 말이면 null
        internal static string StateName(string word)
        {
            string ko;
            if (string.Equals(word, "new", StringComparison.OrdinalIgnoreCase)) return "새 항목";
            return !string.Equals(word, "left", StringComparison.OrdinalIgnoreCase) && States.TryGetValue(word, out ko) ? ko : null;
        }

        internal static bool IsCommand(string word)
        {
            return Commands.ContainsKey(word);
        }

        // 값이 정해진 이름표("Status: Open"). 번역기는 앞뒤가 없는 짧은 값을 자주 다른 뜻으로 옮긴다("State: Disabled" → "주: 장애인", "Quality: Auto" → "품질: 자동차").
        //  Author·Title·From 처럼 사람 이름이나 제목이 오는 이름표는 넣지 않는다
        private static readonly Dictionary<string, string> Settings = Map(
            "status=상태|state=상태|health=상태|condition=상태|priority=우선순위|severity=심각도|urgency=긴급도|impact=영향|importance=중요도|difficulty=난이도|level=레벨|quality=품질|" +
            "order status=주문 상태|delivery status=배송 상태|payment status=결제 상태|connection status=연결 상태|" +
            "theme=테마|appearance=모양|color=색상|colour=색상|size=크기|text size=텍스트 크기|font size=글꼴 크기|icon size=아이콘 크기|layout=레이아웃|position=위치|alignment=맞춤|orientation=방향|direction=방향|" +
            "sort=정렬|sort by=정렬 기준|sorted by=정렬 기준|order by=정렬 기준|group by=그룹화 기준|filter=필터|filter by=필터 기준|show=표시|view=보기|mode=모드|speed=속도|" +
            "language=언어|type=유형|category=카테고리|default=기본값|scope=범위|access=액세스|visibility=공개 범위|permission=권한|permissions=권한|role=역할|gender=성별|sex=성별|" +
            "sound=소리|audio=오디오|microphone=마이크|camera=카메라|bluetooth=블루투스|wi-fi=Wi-Fi|network=네트워크|connection=연결|signal=신호|signal strength=신호 강도|notifications=알림|" +
            "battery=배터리|power=전원|sync=동기화|backup=백업|security=보안|password strength=비밀번호 강도|availability=이용 가능 여부|stock=재고|result=결과|outcome=결과|build=빌드|tests=테스트|" +
            "period=기간|frequency=빈도|repeat=반복|billing=결제|plan=요금제");
        private static readonly Dictionary<string, string> Values = Map(
            "open=열림|new=신규|used=중고|hard=어려움|large=크게|small=작게|extra large=아주 크게|normal=보통|text=텍스트|left=왼쪽|right=오른쪽|top=위쪽|bottom=아래쪽|male=남성|female=여성|" +
            "daily=매일|weekly=매주|monthly=매월|yearly=매년|annually=매년|allowed=허용됨|denied=거부됨|successful=성공|unlimited=무제한|beginner=초급|intermediate=중급|expert=전문가|" +
            "charging=충전 중|read-only=읽기 전용|premium=프리미엄|unstable=불안정|" +
            "red=빨강|blue=파랑|green=초록|yellow=노랑|orange=주황|purple=보라|pink=분홍|brown=갈색|black=검정|white=흰색|gray=회색|grey=회색|silver=실버|gold=골드|navy=네이비|navy blue=네이비|beige=베이지|ivory=아이보리|khaki=카키|charcoal=차콜|light blue=하늘색|dark blue=남색|light gray=연회색|light grey=연회색|dark gray=진회색|dark grey=진회색|like new=거의 새것");
        private static readonly Dictionary<string, string> SortValues = Map(
            "new=최신순|top=인기순|best=추천순|hot=인기순|old=오래된순|newest=최신순|newest first=최신순|latest=최신순|most recent=최신순|recent=최신순|oldest=오래된순|oldest first=오래된순|relevance=관련도순|most relevant=관련도순|best match=관련도순|" +
            "popularity=인기순|popular=인기순|most popular=인기순|rating=평점순|top rated=평점순|featured=추천순|recommended=추천순|alphabetical=이름순|name=이름|date=날짜|size=크기|type=유형|price=가격");
        private static readonly HashSet<string> PlainValues = new HashSet<string>("on off enabled disabled none yes no unknown".Split(' '), StringComparer.OrdinalIgnoreCase);

        // 값이 정해진 이름표의 우리말. 아니면 null
        internal static string SettingName(string name)
        {
            string ko;
            return Settings.TryGetValue(name, out ko) ? ko : null;
        }

        // 어느 이름표 뒤에 와도 뜻이 하나인 값("Dark mode: Off")
        internal static bool IsPlainValue(string value)
        {
            return PlainValues.Contains(value);
        }

        // 그 이름표 뒤에서 값이 갖는 뜻. 따로 정한 것이 없으면 null(사전의 뜻을 쓴다)
        internal static string SettingValue(string name, string value)
        {
            string n = name.ToLowerInvariant(), v = value.ToLowerInvariant(), ko;
            if (n.EndsWith(" status", StringComparison.Ordinal)) n = "status";
            else if (n == "colour") n = "color";
            if (n.IndexOf("sort", StringComparison.Ordinal) >= 0 || n == "order by") return SortValues.TryGetValue(v, out ko) ? ko : null;
            if ((n == "access" || n == "permission" || n == "permissions" || n == "mode") && v == "read") return "읽기";
            if (n == "color" && v == "clear") return "투명";
            if (n == "status")
            {
                switch (v)
                {
                    case "delivered": return "배송됨";
                    case "paid": return "결제됨";
                    case "returned": return "반품됨";
                }
            }
            if (v == "stable" && (n == "status" || n == "state" || n == "health" || n == "condition" || n == "connection" || n == "signal" || n == "network")) return "안정적";
            if (n == "size")
            {
                switch (v)
                {
                    case "small": return "소형";
                    case "medium": return "중형";
                    case "large": return "대형";
                    case "extra large": return "특대형";
                }
            }
            if (n == "camera" && (v == "back" || v == "front")) return v == "back" ? "후면" : "전면";
            if (n == "category" && v == "health") return "건강";
            if (n == "battery" && (v == "full" || v == "low")) return v == "full" ? "완전히 충전됨" : "부족";
            if (n == "condition" && v == "new") return "새 제품";
            if (v == "normal" && (n == "status" || n == "state" || n == "health" || n == "condition" || n == "battery" || n == "connection" || n == "result")) return "정상";
            if (n == "period" || n == "billing" || n == "plan" || n == "view")
            {
                switch (v)
                {
                    case "daily": return "일간";
                    case "weekly": return "주간";
                    case "monthly": return "월간";
                    case "yearly": case "annually": case "annual": return "연간";
                }
            }
            return Values.TryGetValue(v, out ko) ? ko : null;
        }

        // ---- 번역기가 낸 답을 바로잡기 ----

        private static readonly Regex WaitingRx = new Regex(@"^waiting for\s+\S", Opt);
        private static readonly Regex WaitingKo = new Regex(@"^(?<x>.+?)(?:을|를)?\s*(?:기다리(?:기|며|면서|는|는 중|고 있음|고 있습니다|고 있다|고)|기다림|대기|대기 중입니다|대기하는 중)$", RegexOptions.CultureInvariant);
        // 찾을 대상을 말하는 짧은 이름표("Search models", "Search the marketplace"가 아니라 "Search Marketplace").
        //  "Search results·ads·trends·failed" 처럼 search 가 이름의 앞부분이거나 문장이면 그대로 둔다
        private static readonly Regex SearchRx = new Regex(@"^search\s+(?:for\s+)?(?!(?:and|or|for|in|with|by|the|to|again|exclude|include|instead|path)\b)(?:[a-z-]+\s+){0,2}" +
            @"(?!(?:results|settings|options|engines|terms|words|keywords|queries|filters|patterns|parameters|suggestions|tools|ads|campaigns|rankings|ranks|trends|analytics|insights|statistics|stats|algorithms|" +
            @"indexes|functions|features|boxes|bars|fields|pages|tips|modes|types|areas|scopes|criteria|providers|operators|strings|services|status|progress|process|access|success|analysis)\b)" +
            @"(?:[a-z-]+s|music|marketplace|code|workspace|catalog|library|documentation|text|news|mail|email|inbox|community|directory|database|store|web|site|map|content|chat|everything|anything)\s*(?:\.{3}|…)?$", Opt);
        private static readonly Regex SearchKo = new Regex(@"^검색 (?<x>.+?)\s*(?<dots>\.{3}|…)?$", RegexOptions.CultureInvariant);
        private static readonly Regex NumberGap = new Regex(@"(?<=\d) (?=(?:초|분|시간|일|개월|년|월|명|개|번)(?:$|[\s,.)]|의|이|은|는|을|를|가|에|로|으로|간|동안|부터|까지|마다|씩|당|입니|후|전)|" +
            @"(?:주|회|원)(?:$|[\s,.)]|이|는|은|를|을|에|간|동안|부터|까지|마다|씩|입니))", RegexOptions.CultureInvariant);
        private static readonly Regex BecameGap = new Regex(@"(?<=[가-힣]{2}) 됨(?![가-힣])", RegexOptions.CultureInvariant);
        private static readonly char[] Digits = "0123456789".ToCharArray();
        private static readonly Regex NumberSign = new Regex(@"\bnos?\.\s?\d", Opt);
        private static readonly Regex NoAsAnswer = new Regex(@"(?<![가-힣])아니(?:요|오|다)?\s?\.\s?(?=\d)", RegexOptions.CultureInvariant);

        private static readonly Regex Negated = new Regex(@"^(?:not|no|non|without|do not|don't|never)\b", Opt);

        // 번역기가 붙여 쓰는 꼴: "사용할 수있는", "사용자를위한", "커넥터는이 제품에서", "꺼졌습니다.이 세션"
        private static readonly Regex GluedThis = new Regex(@"(?<=[가-힣])(는|의|에|(?<![젊늙낡])은)이 (?=[가-힣])", RegexOptions.CultureInvariant);
        private static readonly Regex GluedFor = new Regex(@"(?<=[가-힣][을를])위(?=[한해])", RegexOptions.CultureInvariant);
        private static readonly Regex GluedSentence = new Regex(@"(?<=[가-힣][다요]\.)(?=[가-힣])", RegexOptions.CultureInvariant);
        private static readonly Regex SaysThis = new Regex(@"\b(?:this|these)\b", Opt);
        private static string FixGaps(string source, string r)
        {
            if (r.IndexOf(" 수있", StringComparison.Ordinal) >= 0) r = r.Replace(" 수있", " 수 있");
            if (r.IndexOf("위한", StringComparison.Ordinal) > 0 || r.IndexOf("위해", StringComparison.Ordinal) > 0) r = GluedFor.Replace(r, " 위");
            if (r.IndexOf("이 ", StringComparison.Ordinal) > 0 && SaysThis.IsMatch(source)) r = GluedThis.Replace(r, "$1 이 ");
            return r.IndexOf('.') > 0 ? GluedSentence.Replace(r, " ") : r;
        }
        private static readonly char[] MoneySigns = "$€£¥₩".ToCharArray();
        private static readonly Regex SignGap = new Regex(@"(?<=[$€£¥₩])\s(?=\d)", RegexOptions.CultureInvariant);

        // 번역기 답에서 늘 같은 꼴로 나오는 잘못을 바로잡는다. 두 번 불러도 결과가 같다(저장된 옛 번역을 읽을 때도 쓴다)
        internal static string Fix(string source, string result)
        {
            if (string.IsNullOrEmpty(result) || string.IsNullOrEmpty(source)) return result;
            string r = result;
            if (r.IndexOfAny(MoneySigns) >= 0 && !SignGap.IsMatch(source)) r = SignGap.Replace(r, "");  // "최대 $ 20" → "최대 $20"
            r = FixGaps(source, r);
            if (HasNumberGap(r)) r = NumberGap.Replace(r, "");                                        // "3 일 전" → "3일 전"
            if (r.IndexOf("아니", StringComparison.Ordinal) >= 0 && NumberSign.IsMatch(source)) r = NoAsAnswer.Replace(r, "No. "); // "No. 3 pump" → "아니. 3 펌프"
            if (source.Length > 72) return r;
            string s = source.Trim();
            if (s.Length == 0) return r;
            // 이름표 뒤에 영어 원문이 그대로 되풀이된 것("기본값으로 설정Set as default")
            if (r.Length > s.Length + 1 && s.IndexOf(' ') > 0 && r.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                string head = r.Substring(0, r.Length - s.Length).TrimEnd();
                if (head.Length >= 2 && TextFilters.HasKoreanChars(head))
                {
                    if (head[head.Length - 1] == ':') return s;                                       // "관련 리뷰: Checkout to…": 옮긴 말이 없다
                    if (!Negated.IsMatch(s)) r = head;
                }
            }
            char tail = s[s.Length - 1];
            if (tail == '.' && !s.EndsWith("...", StringComparison.Ordinal) || tail == '!' || tail == '?' || tail == ';') return r;   // 여기부터는 이름표만
            int words = 1;
            for (int i = 0; i < s.Length; i++) if (s[i] == ' ') words++;
            if (words > 6) return r;
            // 값 뒤에 홀로 남은 조사("WAVE HEIGHT 3.5 m" → "파고 3.5 m는")
            if (r.Length > 3 && r[r.Length - 2] == tail && !(tail >= '가' && tail <= '힣') && "은는이가을를".IndexOf(r[r.Length - 1]) >= 0 && s.IndexOfAny(Digits) >= 0) r = r.Substring(0, r.Length - 1);
            if (r.IndexOf(" 됨", StringComparison.Ordinal) > 0) r = BecameGap.Replace(r, "됨");           // "업로드 됨" → "업로드됨"
            r = RestoreEnding(s, r);
            // 한두 낱말 이름표 앞에 붙는 "분류: "(백과사전 글로 배운 흔적). 원문이 갈래를 말하거나 원문에도 쌍점이 있으면 그대로 둔다
            if (r.Length > 4 && r.StartsWith("분류: ", StringComparison.Ordinal) && (s.IndexOf(':') < 0 || r.IndexOf(':', 3) > 0) &&
                !s.StartsWith("categor", StringComparison.OrdinalIgnoreCase) && s.IndexOf("classif", StringComparison.OrdinalIgnoreCase) < 0)
            {
                while (r.StartsWith("분류:", StringComparison.Ordinal)) r = r.Substring(3).Trim();
                if (r.Length == 0) return s;
            }
            // 앞의 갈래 이름을 빼먹거나 사전과 다르게 부른 것("Category: Books" → "책", "분류: 책")
            if (s.StartsWith("Category: ", StringComparison.OrdinalIgnoreCase))
            {
                if (r.StartsWith("분류: ", StringComparison.Ordinal)) r = "카테고리: " + r.Substring(4);
                else if (r.IndexOf(':') < 0) r = "카테고리: " + r;
            }
            if (WaitingRx.IsMatch(s))
            {
                Match w = WaitingKo.Match(r);
                if (w.Success && w.Groups["x"].Value.Trim().Length >= 2 && !w.Groups["x"].Value.TrimEnd().EndsWith("기", StringComparison.Ordinal)) return w.Groups["x"].Value.Trim() + " 대기 중";
            }
            // 어순이 뒤집힌 "검색 음악" → "음악 검색"
            if (r.Length > 4 && r.StartsWith("검색 ", StringComparison.Ordinal) && SearchRx.IsMatch(s))
            {
                Match k = SearchKo.Match(r);
                string x = k.Groups["x"].Value;
                if (k.Success && x.Length >= 2 && TextFilters.HasKoreanChars(x) && !x.EndsWith("검색", StringComparison.Ordinal) && "다요오까".IndexOf(x[x.Length - 1]) < 0)
                    r = x + " 검색" + k.Groups["dots"].Value;
            }
            return r;
        }

        // 예전 판(v6.0.3 까지)이 끝의 '은·는'을 잘라 저장한 꾸미는 말("좋" ← "좋은", "사용할 수 있" ← "사용할 수 있는").
        //  이 글자들로 끝나는 우리말 낱말은 없다('남'·'벗'·'곧'은 있어서 뺀다)
        private static string RestoreEnding(string s, string r)
        {
            char last = r[r.Length - 1];
            if (last < '가' || last > '힣') return r;
            if (last == '있' || last == '없') return r + "는";
            if (last != '남' && last != '벗' && last != '곧' && TranslationPipeline.StemsBeforeEun.IndexOf(last) >= 0) return r + "은";
            string word = r.Substring(r.LastIndexOf(' ') + 1);
            if (word == "작" || word == "나" && r.EndsWith("더 나", StringComparison.Ordinal)) return r + "은";     // 시작·제작 같은 말은 그대로
            // "Growing" → "성장하", "Shining" → "빛나"
            if (s.IndexOf(' ') < 0 && s.EndsWith("ing", StringComparison.OrdinalIgnoreCase) && !ActingNoun.IsMatch(word) &&
                ((last == '하' || last == '되') && word.Length >= 3 || TranslationPipeline.IsModifyingVerb(r + "는"))) return r + "는";
            return r;
        }

        private static readonly Regex ActingNoun = new Regex(@"^(?:배우|가지|고치|달리|반짝이|깜박이)$|(?:부|저|인|강|낙|투|이|지|산|영|축|격|비)하$", RegexOptions.CultureInvariant);

        private static bool HasNumberGap(string r)
        {
            for (int i = 1; i + 1 < r.Length; i++)
                if (r[i] == ' ' && r[i - 1] >= '0' && r[i - 1] <= '9' && r[i + 1] >= '가' && r[i + 1] <= '힣') return true;
            return false;
        }
    }
}
