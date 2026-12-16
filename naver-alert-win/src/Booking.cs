// ============================================================
// 네이버 예약(강사 상담) 공개 현황 조회 · 변동 비교
// ------------------------------------------------------------
// 첫토익·역전토익과 같은 방식: 공개 예약 페이지가 쓰는 GraphQL(hourlySchedule).
//   - 인증 불필요 · 조회 전용 · 예약자 정보 없음(칸마다 예약 수·정원뿐)
//   - 날짜는 시간대 표시 없이 보낸다(+09:00 을 붙이면 본문 오류)
//   - 응답 모양이 이상하면 0으로 메우지 않고 그 강사를 '실패'로 둔다
//     (0으로 메우면 예약이 전부 '취소'로 보이는 거짓 알림이 난다)
// 강사 목록은 사물함 웹(api/naver-booking.js)과 같다 — 바뀌면 둘 다 고친다.
// ============================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace YbmNaverAlert
{
    sealed class Item
    {
        public readonly string Id, Name;
        public Item(string id, string name) { Id = id; Name = name; }
    }

    // 예약 칸 하나 — T 는 한국 시각 "yyyy-MM-dd HH:mm"
    sealed class Slot
    {
        public string T;
        public int B;      // 예약 수 (bookingCount) — 화면용 목록(WithView)에서는 실제 예약 수
        public int S;      // 정원 (stock) — 화면용 목록에서는 유령을 뺀 정원
        public bool Open;  // 판매일·영업일 여부
        public SlotMark Mark;  // 화면 표시용 (아래 Booking.Diff 참고)
        public Slot Copy() { return (Slot)MemberwiseClone(); }
    }

    // Hold   = 예약이 줄어든 것으로 보여 지켜보는 중('취소 확인 중') — 화면에는 직전 예약 수를 그대로 둔다
    // Closed = 시작이 가까워 네이버가 목록에서 먼저 뺀 칸 — 마지막으로 확인된 예약 수를 그대로 둔다
    enum SlotMark { None, Hold, Closed }

    sealed class ItemResult
    {
        public Item Item;
        public bool Ok;
        public string Error;
        public List<Slot> Slots;
    }

    sealed class Change
    {
        public DateTime DetectedAt;   // 감지 시각(한국 시각)
        public bool Booked;           // true = 예약이 늘어남, false = 줄어듦(취소)
        public string ItemId, Name, T;
        public int Diff, B, S;
        public DateTime? SentAt;      // [복사] 로 강사님께 보낸 시각 — '이미 전송됨' 표시 (이 PC 기준)
    }

    static class Kst
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly string[] Week = { "일", "월", "화", "수", "목", "금", "토" };

        // 한국 벽시계 시각 (PC 시간대와 무관)
        public static DateTime Now { get { return DateTime.UtcNow.AddHours(9); } }
        public static string Ymd(DateTime d) { return d.ToString("yyyy-MM-dd", Inv); }
        public static string Stamp(DateTime d) { return d.ToString("yyyy-MM-dd HH:mm", Inv); }

        // "2026-10-15" → "10/15(목)"
        public static string Day(string ymd)
        {
            var d = DateTime.ParseExact(ymd, "yyyy-MM-dd", Inv);
            return d.Month + "/" + d.Day + "(" + Week[(int)d.DayOfWeek] + ")";
        }

        // "2026-10-15 15:00" → "10/15(목) 15:00"
        public static string When(string t) { return Day(t.Substring(0, 10)) + " " + t.Substring(11, 5); }
    }

    static class Booking
    {
        public const int BusinessTypeId = 12;
        public const string BusinessId = "459658";
        public static readonly Item[] Items =
        {
            new Item("4139011", "역전토익"),
            new Item("6523641", "벨라토익"),
            new Item("3736463", "첫토익"),
            new Item("6247491", "독한토익"),
            new Item("6108857", "밀착토익"),
            new Item("7270580", "브라이언오픽"),
        };

        // 예약을 여는 기간보다 길어야 먼 날짜 예약도 변동으로 잡힌다
        public const int DaysAhead = 60;
        public static string Endpoint = "https://m.booking.naver.com/graphql";

        const string Query = "query hourlySchedule($scheduleParams: ScheduleParams) { schedule(input: $scheduleParams) { bizItemSchedule { hourly { unitStartTime bookingCount stock isUnitSaleDay isUnitBusinessDay } } } }";
        const string UA = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";

        static bool tlsSet;

        // 연결 설정: TLS 1.2 보장(오래된 .NET 기본값은 TLS 1.0), 6명 동시 조회, 'Expect: 100-continue' 끔
        static void EnsureNet()
        {
            if (tlsSet) return;
            tlsSet = true;
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
            ServicePointManager.Expect100Continue = false;
            if (ServicePointManager.DefaultConnectionLimit < 8) ServicePointManager.DefaultConnectionLimit = 8;
        }

        public static string PageUrl(string itemId, string day)
        {
            var u = "https://m.booking.naver.com/booking/12/bizes/" + BusinessId + "/items/" + itemId;
            return day == null ? u : u + "?startDateTime=" + day + "T00%3A00%3A00%2B09%3A00";
        }

        public static string RequestJson(Item it, string from, string to)
        {
            var p = new Dictionary<string, object>
            {
                { "businessTypeId", BusinessTypeId },
                { "businessId", BusinessId },
                { "bizItemId", it.Id },
                { "startDateTime", from + "T00:00:00" },
                { "endDateTime", to + "T23:59:59" },
                { "fixedTime", true },
            };
            var body = new Dictionary<string, object>
            {
                { "operationName", "hourlySchedule" },
                { "query", Query },
                { "variables", new Dictionary<string, object> { { "scheduleParams", p } } },
            };
            return new JavaScriptSerializer().Serialize(body);
        }

        public static async Task<ItemResult> FetchAsync(Item it, string from, string to)
        {
            var r = new ItemResult { Item = it };
            try
            {
                r.Slots = Parse(await PostAsync(Endpoint, RequestJson(it, from, to), PageUrl(it.Id, null), 25000).ConfigureAwait(false));
                r.Ok = true;
            }
            catch (Exception e)
            {
                r.Ok = false;
                r.Error = Describe(e);
            }
            return r;
        }

        // HttpWebRequest(System.dll)만 쓴다 — 윈도우 10 어느 버전의 .NET 에도 있다.
        // 비동기 호출에는 Timeout 이 안 걸리므로 직접 끊는다.
        static async Task<string> PostAsync(string url, string json, string referer, int timeoutMs)
        {
            EnsureNet();
            var req = (HttpWebRequest)WebRequest.Create(url);
            if (req.Proxy != null) req.Proxy.Credentials = CredentialCache.DefaultCredentials;  // 회사 프록시 대응
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "*/*";
            req.UserAgent = UA;
            req.Referer = referer;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.KeepAlive = true;
            var body = Encoding.UTF8.GetBytes(json);
            req.ContentLength = body.Length;

            var work = SendAsync(req, body);
            if (await Task.WhenAny(work, Task.Delay(timeoutMs)).ConfigureAwait(false) != work)
            {
                try { req.Abort(); } catch { }
                throw new TimeoutException("시간 초과");
            }
            return await work.ConfigureAwait(false);
        }

        static async Task<string> SendAsync(HttpWebRequest req, byte[] body)
        {
            using (var rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
                await rs.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            HttpWebResponse res;
            try { res = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false); }
            catch (WebException we)
            {
                var er = we.Response as HttpWebResponse;
                if (er == null) throw;
                using (er) throw new Exception("네이버 응답 " + (int)er.StatusCode);
            }
            using (res)
            using (var st = res.GetResponseStream())
            using (var rd = new StreamReader(st, Encoding.UTF8))
            {
                // 정상 응답은 수십 KB — 비정상적으로 큰 응답은 읽다가 끊는다(메모리 보호)
                var sb = new StringBuilder();
                var buf = new char[16384];
                int n;
                while ((n = await rd.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    sb.Append(buf, 0, n);
                    if (sb.Length > MaxResponseChars) throw new Exception("응답이 너무 큼");
                }
                return sb.ToString();
            }
        }

        const int MaxResponseChars = 4 * 1024 * 1024;

        static string Describe(Exception e)
        {
            if (e is TimeoutException || e is TaskCanceledException) return "시간 초과";
            var inner = e;
            while (inner.InnerException != null) inner = inner.InnerException;  // 연결 오류는 원인이 안쪽에 있다
            return Cut(inner.Message, 160);
        }

        static string Cut(string s, int n) { return s.Length > n ? s.Substring(0, n) : s; }

        static readonly Regex TimeRe = new Regex(@"^([0-9]{4}-[0-9]{2}-[0-9]{2})[ T]([0-9]{2}:[0-9]{2})", RegexOptions.CultureInvariant);

        // 응답 → 칸 목록. 하나라도 이상하면 통째로 거절(예외)
        public static List<Slot> Parse(string text)
        {
            object root;
            try { root = new JavaScriptSerializer { MaxJsonLength = MaxResponseChars, RecursionLimit = 32 }.DeserializeObject(text); }
            catch { throw new Exception("응답이 JSON 이 아님"); }
            var o = root as IDictionary<string, object>;
            if (o == null) throw new Exception("응답이 JSON 객체가 아님");

            var errors = Get(o, "errors") as IList;
            if (errors != null && errors.Count > 0)
            {
                var msg = Get(errors[0], "message") as string;
                throw new Exception("네이버 오류: " + Cut(msg ?? "알 수 없음", 160));
            }

            var hourly = Get(Get(Get(Get(o, "data"), "schedule"), "bizItemSchedule"), "hourly") as IList;
            if (hourly == null) throw new Exception("hourly 목록 없음 (응답 모양이 바뀌었을 수 있음)");

            var byTime = new Dictionary<string, Slot>();
            var list = new List<Slot>();
            for (int i = 0; i < hourly.Count; i++)
            {
                var h = hourly[i] as IDictionary<string, object>;
                if (h == null) throw new Exception(i + "번째 칸이 객체가 아님");
                var ts = Get(h, "unitStartTime") as string;
                var m = ts == null ? null : TimeRe.Match(ts);
                if (m == null || !m.Success) throw new Exception(i + "번째 칸 시각 오류");
                int b, s;
                if (!Count(Get(h, "bookingCount"), out b)) throw new Exception(i + "번째 칸 bookingCount 오류");
                if (!Count(Get(h, "stock"), out s)) throw new Exception(i + "번째 칸 stock 오류");
                bool open = !IsFalse(Get(h, "isUnitSaleDay")) && !IsFalse(Get(h, "isUnitBusinessDay"));
                string t = m.Groups[1].Value + " " + m.Groups[2].Value;

                Slot same;
                if (byTime.TryGetValue(t, out same)) { same.B += b; same.S += s; same.Open |= open; }  // 같은 시각이 또 오면 합친다
                else { var sl = new Slot { T = t, B = b, S = s, Open = open }; byTime[t] = sl; list.Add(sl); }
            }
            list.Sort((x, y) => string.CompareOrdinal(x.T, y.T));
            return list;
        }

        static object Get(object o, string k)
        {
            var d = o as IDictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(k, out v) ? v : null;
        }

        static bool IsFalse(object v) { return v is bool && !(bool)v; }

        static bool Count(object v, out int n)
        {
            n = 0;
            if (v is int) n = (int)v;
            else if (v is long) { var l = (long)v; if (l < 0 || l >= 10000) return false; n = (int)l; }
            else if (v is decimal) { var d = (decimal)v; if (d != decimal.Truncate(d) || d < 0 || d >= 10000) return false; n = (int)d; }
            else if (v is double) { var d = (double)v; if (d != Math.Floor(d) || d < 0 || d >= 10000) return false; n = (int)d; }
            else return false;
            return n >= 0 && n < 10000;
        }

        // 네이버 숫자 → 실제 예약 수 (사물함 웹 nbCompare 와 같은 규칙)
        //  네이버는 업체(파트너센터)에서 예약을 취소하면 예약 수(bookingCount)는 그대로 두고 정원(stock)만 1 늘리기도 한다.
        //  그 예약 수를 그대로 세면 이미 취소된 예약이 계속 '예약'으로 보인다(2026-12-16 벨라토익).
        //  그래서 칸마다 '실제 예약'과 '취소됐는데 네이버가 아직 세는 예약(유령)'을 따로 센다.
        //   - 처음 보는 칸: 상담 정원은 1이라, 정원이 1을 넘는 만큼은 유령으로 본다
        //   - 예약 수가 늘면 → 새 예약
        //   - 예약이 있는 칸의 정원이 늘면 → 그만큼 취소 (예약 수가 함께 줄었으면 한 건으로 본다)
        //   - 예약 수가 줄면 → 실제 예약부터 취소, 실제 예약이 없으면 유령이 지워진 것(알림 없음)
        // 줄어드는 변화는 한 번 보고 바로 반영하지 않는다 — 네이버가 잠깐 이상한 값을 주는 때가 있다
        // (강사 일정을 고치는 동안 등: 예약이 0으로 보이거나 칸이 통째로 빠졌다가 돌아온다)
        public const int HoldMinutes = 4;           // 줄어든 채 이만큼 계속되면 반영(실제 예약이 줄었으면 취소)
        public const int WipeHoldMinutes = 20;      // 한 강사의 오늘 예약이 한꺼번에 전부 빠지면 이만큼 기다린다 · 오늘이 아닌 칸도 이만큼
        public const int VanishGuardMinutes = 60;   // 시작이 이만큼 안 남은 칸은 네이버가 예약이 있어도 먼저 닫는다
        public const int GapMinutes = 10;           // 직전 확인이 이보다 오래전이면(꺼져 있다 켜짐) 확인 중이던 것도 다시 센다
        const string AtKey = "@at";
        static readonly DateTime Epoch = new DateTime(2000, 1, 1);

        sealed class Drop { public string K, T; public Slot Sl; public bool Live, Gone; public int A, P, A2, P2, S2; public int? S; }

        static string Base(string key) { return key.Length > 0 && "?~^!".IndexOf(key[0]) >= 0 ? key.Substring(1) : key; }

        // 처음 보는 칸(또는 예전 기록)의 유령 추정 — 상담 정원은 1이라 1을 넘는 정원만큼
        public static int Ghost(int b, int s) { return Math.Min(b, Math.Max(0, s - 1)); }

        // 확정 상태(실제 a · 유령 p · 정원 s)에서 네이버 값(b2, s2)으로 넘어갈 때 — 늘어난 예약 수와 줄어든 정원은 먼저 반영해 둔다(d, u ≥ 0)
        public static void Settle(int a, int p, int s, int b2, int s2, out int a2, out int p2)
        {
            int d = a + p - b2, u = s2 - s;
            int h = Math.Min(d, Math.Min(u, a));    // 예약 수 감소 + 정원 증가 = 취소 한 건
            int c = Math.Min(u - h, a - h);         // 남은 정원 증가 = 업체 취소(예약 수는 그대로 → 유령)
            int r = Math.Min(d - h, a - h - c);     // 남은 예약 수 감소 = 실제 예약 취소, 넘치는 만큼은 유령이 지워진 것
            a2 = a - h - c - r;
            p2 = p + c - (d - h - r);
        }

        // 직전 기록(prev)과 비교해 변동 목록을 만들고, 다음 기록을 next 에 채운다. **오늘 칸만** 알린다.
        //   - prev == null(첫 실행): 기준선만 저장, 알림 없음
        //   - 오늘이 아닌 칸 · 지나간 칸: 알리지 않음 (오늘이 아닌 칸의 줄어드는 변화는 기록만 WipeHoldMinutes 늦게, 화면에는 바로)
        //   - 실제 예약이 늘면: 바로 '예약'
        //   - 줄어드는 변화(예약 수 감소 · 예약 있는 칸의 정원 증가 · 예약 있던 칸이 목록에서 사라짐): 바로 반영하지 않고 '확인 중'
        //     HoldMinutes 넘게 계속 그대로일 때만 반영, 실제 예약이 줄었으면 '취소'
        //     한 강사의 오늘 예약 2건 이상이 한꺼번에 전부 0이 되거나 오늘 칸이 통째로 사라지면 WipeHoldMinutes 기다린다
        //   - 시작 VanishGuardMinutes 안쪽 칸이 사라지면: 네이버가 먼저 닫은 것 · 알리지 않고 마지막 예약 수 유지
        //   - 조회 실패한 강사: 직전 기록(확인 중 포함)을 그대로 넘기고 비교하지 않음
        // 기록: "강사|시각" → 실제 예약 수, "^강사|시각" → 네이버 정원, "!강사|시각" → 유령 수(있을 때만),
        //       "~강사|시각" → 줄어든 것을 처음 본 시각(분), "@at" → 마지막 확인 시각(분)
        //       예전 기록("강사|시각" → 네이버 예약 수, "^" 없음 · "?강사|시각")은 지금 정원으로 유령을 추정해 조용히 맞춘다
        // view 에는 화면에 보일 값이 네이버 값과 다른 칸(실제 예약 수 · 실제 정원 · 확인 중 · 네이버가 먼저 닫은 칸)을 강사별로 담는다 → WithView
        public static List<Change> Diff(Dictionary<string, int> prev, IList<ItemResult> results, string nowKst, Dictionary<string, int> next, DateTime detectedAt, Dictionary<string, List<Slot>> view)
        {
            var changes = new List<Change>();
            string today = nowKst.Substring(0, 10);
            var nowT = DateTime.ParseExact(nowKst, "yyyy-MM-dd HH:mm", Kst.Inv);
            string soon = Kst.Stamp(nowT.AddMinutes(VanishGuardMinutes));
            int nowMin = (int)(nowT - Epoch).TotalMinutes;
            int lastAt;
            bool fresh = prev == null || !prev.TryGetValue(AtKey, out lastAt) || nowMin - lastAt > GapMinutes;
            next[AtKey] = nowMin;

            foreach (var r in results)
            {
                string pre = r.Item.Id + "|";
                var mine = new List<string>();
                if (prev != null)
                    foreach (var key in prev.Keys)
                        if (Base(key).StartsWith(pre, StringComparison.Ordinal)) mine.Add(key);
                if (!r.Ok)
                {
                    foreach (var key in mine) next[key] = prev[key];
                    continue;
                }

                var conf = new Dictionary<string, int>();    // 직전에 확정된 실제 예약 수 (예전 기록은 네이버 예약 수)
                var since = new Dictionary<string, int>();   // 확인 중이면 처음 줄어든 시각(분)
                var stk = new Dictionary<string, int>();     // 직전에 확정된 네이버 정원
                var gh = new Dictionary<string, int>();      // 유령 수
                foreach (var key in mine)
                {
                    string k = Base(key);
                    char c = key[0];
                    if (c == '~') since[k] = prev[key];
                    else if (c == '^') stk[k] = prev[key];
                    else if (c == '!') gh[k] = prev[key];
                    else if (c != '?' || !prev.ContainsKey(k)) conf[k] = prev[key];
                }
                bool seen = mine.Count > 0;
                var present = new Dictionary<string, Slot>();
                var start = new Dictionary<string, int>();   // 이번 확인 전 실제 예약 수
                var cur = new Dictionary<string, int>();     // 이번 값대로면 실제 예약 수
                var drops = new List<Drop>();
                foreach (var sl in r.Slots)
                {
                    string k = pre + sl.T;
                    bool live = prev != null && sl.T.StartsWith(today, StringComparison.Ordinal) && string.CompareOrdinal(sl.T, nowKst) >= 0;   // 오늘 · 아직 안 지난 칸만 알린다
                    present[k] = sl;
                    int a, p, s, known;
                    if (!conf.TryGetValue(k, out known))   // 처음 보는 칸
                    {
                        p = Ghost(sl.B, sl.S); a = sl.B - p;
                        Keep(next, k, a, p, sl.S); cur[k] = a;
                        Show(view, r.Item.Id, sl.T, a, Math.Max(0, sl.S - p), SlotMark.None, sl);
                        if (live && seen && a > 0) changes.Add(MakeChange(r.Item, sl.T, true, a, a, Math.Max(0, sl.S - p), detectedAt));
                        continue;
                    }
                    int st, g;
                    if (!stk.TryGetValue(k, out st)) { s = sl.S; p = Ghost(known, sl.S); a = known - p; }   // 예전 기록
                    else { s = st; p = gh.TryGetValue(k, out g) ? g : 0; a = known; }
                    start[k] = a;
                    int inc = Math.Max(0, sl.B - a - p);
                    a += inc;                        // 예약 수가 늘면 → 새 예약 (바로)
                    if (sl.S < s) s = sl.S;          // 정원이 줄면 → 바로
                    int a2, p2;
                    Settle(a, p, s, sl.B, sl.S, out a2, out p2);
                    if (sl.B == a + p && a2 == a)    // 줄어드는 변화 없음 → 그대로 반영
                    {
                        int cap = Math.Max(0, sl.S - p);
                        Keep(next, k, a, p, sl.S); cur[k] = a;
                        Show(view, r.Item.Id, sl.T, a, cap, SlotMark.None, sl);
                        if (live && inc > 0) changes.Add(MakeChange(r.Item, sl.T, true, inc, a, cap, detectedAt));
                        continue;
                    }
                    cur[k] = a2;
                    var d = new Drop { K = k, T = sl.T, Sl = sl, Live = live, A = a, P = p, S = s, A2 = a2, P2 = p2, S2 = sl.S };
                    if (!live)   // 오늘이 아니거나 지난 칸 — 알리지 않는다 · 화면에는 바로
                    {
                        Show(view, r.Item.Id, sl.T, a2, Math.Max(0, sl.S - p2), SlotMark.None, sl);
                        if (string.CompareOrdinal(sl.T, nowKst) < 0) Keep(next, k, a2, p2, sl.S);
                        else drops.Add(d);
                        continue;
                    }
                    if (inc > 0) changes.Add(MakeChange(r.Item, sl.T, true, inc, a, Math.Max(0, s - p), detectedAt));
                    drops.Add(d);
                }

                var todayKeys = new List<string>();
                foreach (var kv in conf)
                {
                    string t = kv.Key.Substring(pre.Length);
                    if (!t.StartsWith(today, StringComparison.Ordinal) || string.CompareOrdinal(t, nowKst) < 0) continue;   // 나머지 사라진 칸은 기록에서 뺀다
                    todayKeys.Add(kv.Key);
                    if (present.ContainsKey(kv.Key)) continue;
                    int st, g;
                    bool hasStock = stk.TryGetValue(kv.Key, out st);
                    int a = kv.Value, p = hasStock && gh.TryGetValue(kv.Key, out g) ? g : 0;
                    int? s = hasStock ? st : (int?)null;
                    start[kv.Key] = a;
                    if (a <= 0) continue;            // 실제 예약이 없던 칸이 사라짐 → 기록에서 뺀다
                    if (string.CompareOrdinal(t, soon) <= 0) { Keep(next, kv.Key, a, p, s); Show(view, r.Item.Id, t, a, 0, SlotMark.Closed, null); continue; }
                    drops.Add(new Drop { K = kv.Key, T = t, Live = true, Gone = true, A = a, P = p, S = s, A2 = 0 });
                }
                if (drops.Count == 0) continue;

                int before = 0, after = 0;
                bool allGone = todayKeys.Count > 0;
                foreach (var k in todayKeys)
                {
                    bool here = present.ContainsKey(k);
                    if (here) allGone = false;
                    else if (string.CompareOrdinal(k.Substring(pre.Length), soon) <= 0) continue;
                    before += start[k];
                    if (here) after += cur[k];
                }
                int hold = allGone || (before >= 2 && after == 0) ? WipeHoldMinutes : HoldMinutes;
                foreach (var d in drops)
                {
                    int from;
                    if (fresh || !since.TryGetValue(d.K, out from)) from = nowMin;
                    if (nowMin - from >= (d.Live ? hold : WipeHoldMinutes))   // 그만큼 계속 그대로 → 반영 (실제 예약이 줄었으면 '취소')
                    {
                        int cap = d.Gone ? 0 : Math.Max(0, d.S2 - d.P2);
                        if (d.Live && d.A2 < d.A) changes.Add(MakeChange(r.Item, d.T, false, d.A - d.A2, d.A2, cap, detectedAt));
                        if (d.Gone) continue;
                        Keep(next, d.K, d.A2, d.P2, d.S2);
                        if (d.Live) Show(view, r.Item.Id, d.T, d.A2, cap, SlotMark.None, d.Sl);
                        continue;
                    }
                    Keep(next, d.K, d.A, d.P, d.S);
                    next["~" + d.K] = from;
                    if (d.Live) Show(view, r.Item.Id, d.T, d.A, d.Gone ? 0 : Math.Max(0, d.S.Value - d.P), d.A2 < d.A ? SlotMark.Hold : SlotMark.None, d.Sl);
                }
            }
            return changes;
        }

        static void Keep(Dictionary<string, int> next, string k, int a, int p, int? s)
        {
            next[k] = a;
            if (s.HasValue) next["^" + k] = s.Value;
            if (p > 0) next["!" + k] = p;
        }

        // 화면에 보일 값(실제 예약 수 · 실제 정원)이 네이버 값과 다르거나 표시할 것이 있으면 view 에 담는다
        static void Show(Dictionary<string, List<Slot>> view, string id, string t, int a, int cap, SlotMark m, Slot sl)
        {
            if (view == null) return;
            if (sl != null && m == SlotMark.None && a == sl.B && cap == sl.S) return;
            List<Slot> list;
            if (!view.TryGetValue(id, out list)) view[id] = list = new List<Slot>();
            list.RemoveAll(x => x.T == t);
            list.Add(new Slot { T = t, B = a, S = cap, Mark = m });
        }

        // 화면용 칸 목록: 실제 예약 수로 바꾸고, 확인 중인 예약·네이버가 먼저 닫은 예약을 다시 넣는다 (원본은 건드리지 않는다)
        public static List<Slot> WithView(List<Slot> slots, List<Slot> extra)
        {
            var list = slots.Select(x => x.Copy()).ToList();
            if (extra == null) return list;
            foreach (var x in extra)
            {
                var same = list.FirstOrDefault(y => y.T == x.T);
                if (same != null) { same.B = x.B; same.S = x.S; same.Mark = x.Mark; }
                else list.Add(x.Copy());
            }
            list.Sort((a, b) => string.CompareOrdinal(a.T, b.T));
            return list;
        }

        static Change MakeChange(Item it, string t, bool booked, int diff, int b, int s, DateTime at)
        {
            return new Change { DetectedAt = at, Booked = booked, ItemId = it.Id, Name = it.Name, T = t, Diff = diff, B = b, S = s };
        }
    }
}
