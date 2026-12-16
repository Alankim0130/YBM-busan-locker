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
        public int B;      // 예약 수 (bookingCount)
        public int S;      // 정원 (stock)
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

        // 취소는 한 번 보고 바로 알리지 않는다 — 네이버가 잠깐 이상한 값을 주는 때가 있다
        // (강사 일정을 고치는 동안 등: 예약이 0으로 보이거나 칸이 통째로 빠졌다가 돌아온다)
        public const int HoldMinutes = 4;           // 예약 수가 줄거나 칸이 사라진 채 이만큼 계속되면 취소
        public const int WipeHoldMinutes = 20;      // 한 강사의 오늘 예약이 한꺼번에 전부 빠지면 이만큼 기다린다
        public const int VanishGuardMinutes = 60;   // 시작이 이만큼 안 남은 칸은 네이버가 예약이 있어도 먼저 닫는다
        public const int GapMinutes = 10;           // 직전 확인이 이보다 오래전이면(꺼져 있다 켜짐) 확인 중이던 것도 다시 센다
        const string AtKey = "@at";
        static readonly DateTime Epoch = new DateTime(2000, 1, 1);

        sealed class Drop { public string K, T; public int C, B, S; public bool Gone; }

        static string Base(string key) { return key.Length > 0 && (key[0] == '?' || key[0] == '~') ? key.Substring(1) : key; }

        // 직전 기록(prev)과 비교해 변동 목록을 만들고, 다음 기록을 next 에 채운다. **오늘 칸만** 알린다. (사물함 웹 nbCompare 와 같은 규칙)
        //   - prev == null(첫 실행): 기준선만 저장, 알림 없음
        //   - 오늘이 아닌 칸 · 지나간 칸: 기록만 하고 알리지 않음
        //   - 예약 수가 늘면, 또는 목록에 없던 칸이 예약된 채 나타나면: 바로 '예약'
        //   - 예약 수가 줄거나 예약 있던 칸이 목록에서 사라지면: 바로 알리지 않고 '확인 중'
        //     HoldMinutes 넘게 계속 그대로일 때만 '취소'
        //     한 강사의 오늘 예약 2건 이상이 한꺼번에 전부 0이 되거나 오늘 칸이 통째로 사라지면 WipeHoldMinutes 기다린다
        //   - 시작 VanishGuardMinutes 안쪽 칸이 사라지면: 네이버가 먼저 닫은 것 · 알리지 않고 마지막 예약 수 유지
        //   - 조회 실패한 강사: 직전 기록(확인 중 포함)을 그대로 넘기고 비교하지 않음
        // 기록: "강사|시각" → 예약 수, "~강사|시각" → 줄어든 것을 처음 본 시각(분), "@at" → 마지막 확인 시각(분)
        //       (예전 형식 "?강사|시각" → 예약 수 도 읽는다)
        // view 에는 화면에 다시 넣을 칸(확인 중 · 네이버가 먼저 닫은 칸)을 강사별로 담는다 → WithView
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

                var conf = new Dictionary<string, int>();    // 직전에 확정된 예약 수
                var since = new Dictionary<string, int>();   // 확인 중이면 처음 줄어든 시각(분)
                foreach (var key in mine)
                {
                    string k = Base(key);
                    if (key[0] == '~') since[k] = prev[key];
                    else if (key[0] != '?' || !prev.ContainsKey(k)) conf[k] = prev[key];
                }
                bool seen = mine.Count > 0;
                var present = new Dictionary<string, Slot>();
                var drops = new List<Drop>();
                foreach (var s in r.Slots)
                {
                    string k = pre + s.T;
                    int c;
                    bool known = conf.TryGetValue(k, out c);
                    bool live = prev != null && s.T.StartsWith(today, StringComparison.Ordinal) && string.CompareOrdinal(s.T, nowKst) >= 0;   // 오늘 · 아직 안 지난 칸만
                    present[k] = s;
                    if (live && known && s.B < c) { drops.Add(new Drop { K = k, T = s.T, C = c, B = s.B, S = s.S }); continue; }
                    next[k] = s.B;
                    if (!live) continue;
                    if (!known) { if (seen && s.B > 0) changes.Add(MakeChange(r.Item, s.T, true, s.B, s.B, s.S, detectedAt)); }
                    else if (s.B > c) changes.Add(MakeChange(r.Item, s.T, true, s.B - c, s.B, s.S, detectedAt));
                }

                var todayKeys = new List<string>();
                foreach (var kv in conf)
                {
                    string t = kv.Key.Substring(pre.Length);
                    if (!t.StartsWith(today, StringComparison.Ordinal) || string.CompareOrdinal(t, nowKst) < 0) continue;   // 나머지 사라진 칸은 기록에서 뺀다
                    todayKeys.Add(kv.Key);
                    if (present.ContainsKey(kv.Key) || kv.Value <= 0) continue;
                    if (string.CompareOrdinal(t, soon) <= 0) { next[kv.Key] = kv.Value; AddView(view, r.Item.Id, t, kv.Value, 0, SlotMark.Closed); continue; }
                    drops.Add(new Drop { K = kv.Key, T = t, C = kv.Value, Gone = true });
                }
                if (drops.Count == 0) continue;

                int before = 0, after = 0;
                bool allGone = todayKeys.Count > 0;
                foreach (var k in todayKeys)
                {
                    Slot p;
                    bool here = present.TryGetValue(k, out p);
                    if (here) allGone = false;
                    else if (string.CompareOrdinal(k.Substring(pre.Length), soon) <= 0) continue;
                    before += conf[k];
                    if (here) after += p.B;
                }
                int hold = allGone || (before >= 2 && after == 0) ? WipeHoldMinutes : HoldMinutes;
                foreach (var d in drops)
                {
                    int from;
                    if (fresh || !since.TryGetValue(d.K, out from)) from = nowMin;
                    if (nowMin - from >= hold)   // 그만큼 계속 줄어든 채 → 취소
                    {
                        changes.Add(MakeChange(r.Item, d.T, false, d.C - d.B, d.B, d.S, detectedAt));
                        if (!d.Gone) next[d.K] = d.B;
                        continue;
                    }
                    next[d.K] = d.C;
                    next["~" + d.K] = from;
                    AddView(view, r.Item.Id, d.T, d.C, d.S, SlotMark.Hold);
                }
            }
            return changes;
        }

        static void AddView(Dictionary<string, List<Slot>> view, string id, string t, int b, int s, SlotMark m)
        {
            if (view == null) return;
            List<Slot> list;
            if (!view.TryGetValue(id, out list)) view[id] = list = new List<Slot>();
            list.Add(new Slot { T = t, B = b, S = s, Mark = m });
        }

        // 화면용 칸 목록: 확인 중인 예약·네이버가 먼저 닫은 예약을 다시 넣는다 (원본은 건드리지 않는다)
        public static List<Slot> WithView(List<Slot> slots, List<Slot> extra)
        {
            var list = slots.Select(x => x.Copy()).ToList();
            if (extra == null) return list;
            foreach (var x in extra)
            {
                var same = list.FirstOrDefault(y => y.T == x.T);
                if (same != null) { same.B = x.B; same.Mark = x.Mark; }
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
