// 내장 점검 — YBMNaverAlert.exe /selftest
// 네이버 응답 해석·변동 비교·기록 저장이 의도대로 되는지 확인한다(네트워크 불필요).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace YbmNaverAlert
{
    static class SelfTest
    {
        static int fail, pass;

        static void Ok(bool cond, string name)
        {
            if (cond) pass++;
            else { fail++; Console.WriteLine("FAIL  " + name); }
        }

        static string Throws(Action a)
        {
            try { a(); return null; }
            catch (Exception e) { return e.Message; }
        }

        static string H(string t, object b, object s, string extra = "")
        {
            return "{\"unitStartTime\":\"" + t + "\",\"bookingCount\":" + b + ",\"stock\":" + s + extra + "}";
        }

        static string Body(params string[] slots)
        {
            return "{\"data\":{\"schedule\":{\"bizItemSchedule\":{\"hourly\":[" + string.Join(",", slots) + "]}}}}";
        }

        static ItemResult R(Item it, params Slot[] slots) { return new ItemResult { Item = it, Ok = true, Slots = slots.ToList() }; }
        static Slot Sl(string t, int b, int s = 1) { return new Slot { T = t, B = b, S = s, Open = true }; }

        static readonly DateTime T0 = new DateTime(2026, 10, 15, 12, 0, 0);
        static readonly int M0 = (int)(T0 - new DateTime(2000, 1, 1)).TotalMinutes;
        static string Hm(int m) { return Kst.Stamp(T0.AddMinutes(m)); }   // 12:00 + m분

        // 한 번 비교
        static List<Change> D(Dictionary<string, int> prev, string now, out Dictionary<string, int> next, out Dictionary<string, List<Slot>> view, params ItemResult[] rs)
        {
            next = new Dictionary<string, int>();
            view = new Dictionary<string, List<Slot>>();
            return Booking.Diff(prev, rs, now, next, T0, view);
        }

        // from~to 분 동안 2분마다 같은 결과로 확인 → 그동안 나온 변동 전부 (snap 은 마지막 기록, view 는 마지막 화면 칸)
        static List<Change> Run(ref Dictionary<string, int> snap, out Dictionary<string, List<Slot>> view, int from, int to, params ItemResult[] rs)
        {
            var all = new List<Change>();
            view = null;
            for (int m = from; m <= to; m += 2)
            {
                Dictionary<string, int> n;
                all.AddRange(D(snap, Hm(m), out n, out view, rs));
                snap = n;
            }
            return all;
        }

        public static int Run()
        {
            // ── 응답 해석
            var list = Booking.Parse(Body(
                H("2026-10-15 16:00:00", 0, 1, ",\"isUnitSaleDay\":true,\"isUnitBusinessDay\":true"),
                H("2026-10-15 15:00:00", 1, 1),
                H("2026-10-15 15:00:00", 1, 1),
                H("2026-10-16 10:00:00", 0, 1, ",\"isUnitBusinessDay\":false")));
            Ok(list.Count == 3, "parse: 같은 시각 합치기 → 3칸");
            Ok(list[0].T == "2026-10-15 15:00" && list[0].B == 2 && list[0].S == 2, "parse: 시각순 정렬·합산");
            Ok(list[1].T == "2026-10-15 16:00" && list[1].B == 0 && list[1].Open, "parse: 빈 칸");
            Ok(!list[2].Open, "parse: 영업일 아님");

            var e1 = Throws(() => Booking.Parse("{\"errors\":[{\"message\":\"Wrong type\"}]}"));
            Ok(e1 != null && e1.Contains("Wrong type"), "parse: 네이버 오류 → 실패");
            Ok(Throws(() => Booking.Parse(Body("{\"unitStartTime\":\"2026-10-15 15:00:00\",\"stock\":1}"))) != null, "parse: bookingCount 없음 → 실패(0으로 메우지 않음)");
            Ok(Throws(() => Booking.Parse(Body(H("2026-10-15 15:00:00", "1.5", 1)))) != null, "parse: 소수 → 실패");
            Ok(Throws(() => Booking.Parse(Body(H("2026-10-15 15:00:00", "\"1\"", 1)))) != null, "parse: 문자열 숫자 → 실패");
            Ok(Throws(() => Booking.Parse(Body(H("어제", 1, 1)))) != null, "parse: 시각 오류 → 실패");
            Ok(Throws(() => Booking.Parse("<html>")) != null, "parse: JSON 아님 → 실패");
            Ok(Throws(() => Booking.Parse("{\"data\":{}}")) != null, "parse: hourly 없음 → 실패");
            Ok(Booking.Parse(Body()).Count == 0, "parse: 빈 목록 허용");

            // ── 요청 본문: 시간대 표시 없이
            var req = Booking.RequestJson(Booking.Items[0], "2026-10-14", "2026-12-13");
            Ok(req.Contains("\"startDateTime\":\"2026-10-14T00:00:00\"") && req.Contains("\"endDateTime\":\"2026-12-13T23:59:59\"") && !req.Contains("+09"), "request: 날짜 형식");
            Ok(req.Contains("\"bizItemId\":\"4139011\"") && req.Contains("\"businessTypeId\":12") && req.Contains("\"businessId\":\"459658\"") && req.Contains("\"fixedTime\":true"), "request: 업체·상품 번호");
            Ok(req.Contains("\"operationName\":\"hourlySchedule\""), "request: operationName");

            // ── 변동 비교
            var A = Booking.Items[0];
            var B = Booking.Items[1];
            var C = Booking.Items[2];
            var now = Hm(0);
            var at = T0;
            Dictionary<string, int> next0, nn;
            Dictionary<string, List<Slot>> vv;
            var ch0 = D(null, now, out next0, out vv, R(A, Sl("2026-10-15 15:00", 1)));
            Ok(ch0.Count == 0 && next0[A.Id + "|2026-10-15 15:00"] == 1 && next0["^" + A.Id + "|2026-10-15 15:00"] == 1 && next0["@at"] == M0, "diff: 첫 실행은 기준선만 (예약 수·정원)");

            var prev = new Dictionary<string, int>
            {
                { "@at", M0 - 2 },
                { A.Id + "|2026-10-15 15:00", 0 },
                { A.Id + "|2026-10-15 16:00", 1 },
                { A.Id + "|2026-10-15 09:00", 1 },  // 지난 칸
                { A.Id + "|2026-10-16 10:00", 0 },  // 내일 칸
                { B.Id + "|2026-10-15 15:00", 0 },
                { B.Id + "|2026-10-15 18:00", 1 },
                { "~" + B.Id + "|2026-10-15 18:00", M0 - 2 },  // 확인 중
            };
            Dictionary<string, int> next;
            var ch = D(prev, now, out next, out vv,
                R(A, Sl("2026-10-15 09:00", 0), Sl("2026-10-15 15:00", 1), Sl("2026-10-15 16:00", 0), Sl("2026-10-15 17:00", 1), Sl("2026-10-16 10:00", 1)),
                new ItemResult { Item = B, Ok = false, Error = "x" });
            Ok(ch.Count == 2 && ch.All(c => c.Booked), "diff: 오늘 예약 2건은 바로 (지난 칸·내일 칸 제외)");
            Ok(ch.Any(c => c.T == "2026-10-15 15:00" && c.Name == A.Name && c.Diff == 1), "diff: 예약 감지");
            Ok(ch.Any(c => c.T == "2026-10-15 17:00" && c.Diff == 1), "diff: 목록에 없던 칸이 예약된 채 나타나면 예약");
            Ok(next[A.Id + "|2026-10-15 16:00"] == 1 && next["~" + A.Id + "|2026-10-15 16:00"] == M0, "diff: 줄어든 칸은 바로 취소하지 않고 확인 중");
            Ok(vv[A.Id].Count == 1 && vv[A.Id][0].Mark == SlotMark.Hold && vv[A.Id][0].B == 1, "diff: 화면엔 직전 예약 수로 '취소 확인 중'");
            Ok(!ch.Any(c => c.T.StartsWith("2026-10-16")) && next[A.Id + "|2026-10-16 10:00"] == 1 && next[A.Id + "|2026-10-15 09:00"] == 0, "diff: 내일 칸·지난 칸은 기록만");
            Ok(next[B.Id + "|2026-10-15 15:00"] == 0 && next[B.Id + "|2026-10-15 18:00"] == 1 && next["~" + B.Id + "|2026-10-15 18:00"] == M0 - 2, "diff: 조회 실패한 강사는 직전 기록(확인 중 포함) 유지");

            // 줄어듦 → 4분 계속되면 취소
            var snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 1 } };
            var e = Run(ref snap, out vv, 0, 2, R(A, Sl("2026-10-15 16:00", 0)));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-15 16:00"] == 1, "hold: 줄어든 뒤 2분까지는 알리지 않음");
            e = Run(ref snap, out vv, 4, 4, R(A, Sl("2026-10-15 16:00", 0)));
            Ok(e.Count == 1 && !e[0].Booked && e[0].Diff == 1 && e[0].B == 0 && snap[A.Id + "|2026-10-15 16:00"] == 0 && !snap.ContainsKey("~" + A.Id + "|2026-10-15 16:00"), "hold: 4분 계속 줄어 있으면 취소");
            Ok(Run(ref snap, out vv, 6, 10, R(A, Sl("2026-10-15 16:00", 0))).Count == 0, "hold: 취소는 한 번만");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 1 } };
            e = Run(ref snap, out vv, 0, 2, R(A, Sl("2026-10-15 16:00", 0)));
            e.AddRange(Run(ref snap, out vv, 4, 6, R(A, Sl("2026-10-15 16:00", 1))));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-15 16:00"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "hold: 다시 돌아오면 알림 없음");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 1 } };
            e = new List<Change>();
            for (int i = 0; i < 6; i++) { e.AddRange(D(snap, Hm(1), out nn, out vv, R(A, Sl("2026-10-15 16:00", 0)))); snap = nn; }
            Ok(e.Count == 0, "hold: [지금 확인]을 연달아 눌러도 시간이 지나야 취소");

            // 사라진 칸
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { C.Id + "|2026-10-15 18:00", 1 }, { C.Id + "|2026-10-15 19:00", 0 } };
            e = Run(ref snap, out vv, 0, 2, R(C, Sl("2026-10-15 19:00", 0)));
            Ok(e.Count == 0 && snap[C.Id + "|2026-10-15 18:00"] == 1 && vv[C.Id][0].Mark == SlotMark.Hold, "vanish: 사라진 뒤 2분까지는 알리지 않음");
            e = Run(ref snap, out vv, 4, 4, R(C, Sl("2026-10-15 19:00", 0)));
            Ok(e.Count == 1 && !e[0].Booked && e[0].T == "2026-10-15 18:00" && e[0].Diff == 1 && !snap.ContainsKey(C.Id + "|2026-10-15 18:00"), "vanish: 4분 계속 없으면 취소");
            e = Run(ref snap, out vv, 6, 6, R(C, Sl("2026-10-15 18:00", 1), Sl("2026-10-15 19:00", 0)));
            Ok(e.Count == 1 && e[0].Booked, "vanish: 취소 뒤 예약된 채 다시 나타나면 예약");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { C.Id + "|2026-10-15 18:00", 1 }, { C.Id + "|2026-10-15 19:00", 0 } };
            e = Run(ref snap, out vv, 0, 2, R(C, Sl("2026-10-15 19:00", 0)));
            e.AddRange(Run(ref snap, out vv, 4, 4, R(C, Sl("2026-10-15 18:00", 1), Sl("2026-10-15 19:00", 0))));
            Ok(e.Count == 0, "vanish: 다시 나타나면 알림 없음");

            // 시작 1시간 안 남은 칸은 네이버가 먼저 닫는다 → 알리지 않고 그대로 표시
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { C.Id + "|2026-10-15 12:50", 1 }, { C.Id + "|2026-10-15 19:00", 0 } };
            e = Run(ref snap, out vv, 0, 48, R(C, Sl("2026-10-15 19:00", 0)));
            Ok(e.Count == 0 && snap[C.Id + "|2026-10-15 12:50"] == 1 && vv[C.Id][0].Mark == SlotMark.Closed && vv[C.Id][0].B == 1, "guard: 곧 시작할 칸이 사라지면 알리지 않고 마지막 예약 수 표시");
            Run(ref snap, out vv, 50, 52, R(C, Sl("2026-10-15 19:00", 0)));
            Ok(!snap.ContainsKey(C.Id + "|2026-10-15 12:50"), "guard: 시작이 지나면 기록에서 뺌");

            // 한 강사의 오늘 예약이 한꺼번에 전부 빠짐 → 20분 기다림
            var good = R(B, Sl("2026-10-15 14:00", 0), Sl("2026-10-15 14:30", 1), Sl("2026-10-15 15:00", 1), Sl("2026-10-15 16:00", 1), Sl("2026-10-15 17:00", 0));
            var zero = R(B, Sl("2026-10-15 14:00", 0), Sl("2026-10-15 14:30", 0), Sl("2026-10-15 15:00", 0), Sl("2026-10-15 16:00", 0), Sl("2026-10-15 17:00", 0));
            snap = null;
            Run(ref snap, out vv, -4, -2, good);
            e = Run(ref snap, out vv, 0, 18, zero);
            Ok(e.Count == 0 && vv[B.Id].Count == 3 && vv[B.Id].All(x => x.B == 1 && x.Mark == SlotMark.Hold), "wipe: 18분까지 알리지 않고 3건 그대로 표시");
            e = Run(ref snap, out vv, 20, 20, zero);
            Ok(e.Count == 3 && e.All(x => !x.Booked), "wipe: 20분 계속되면 취소 3건");
            // 업체가 3건을 한꺼번에 취소(예약 수 그대로 · 정원만 +1) → 마찬가지로 20분
            var raised = R(B, Sl("2026-10-15 14:00", 0), Sl("2026-10-15 14:30", 1, 2), Sl("2026-10-15 15:00", 1, 2), Sl("2026-10-15 16:00", 1, 2), Sl("2026-10-15 17:00", 0));
            snap = null;
            Run(ref snap, out vv, -4, -2, good);
            e = Run(ref snap, out vv, 0, 18, raised);
            Ok(e.Count == 0 && vv[B.Id].Count(x => x.Mark == SlotMark.Hold) == 3, "business wipe: 18분까지 '취소 확인 중'");
            e = Run(ref snap, out vv, 20, 20, raised);
            Ok(e.Count == 3 && e.All(x => !x.Booked && x.B == 0 && x.S == 1), "business wipe: 20분 뒤 취소 3건");
            Ok(snap[B.Id + "|2026-10-15 14:30"] == 0 && snap["!" + B.Id + "|2026-10-15 14:30"] == 1 && snap["^" + B.Id + "|2026-10-15 14:30"] == 2, "business wipe: 유령으로 기록");
            e = Run(ref snap, out vv, 22, 60, raised);
            Ok(e.Count == 0 && Booking.WithView(raised.Slots, vv[B.Id]).Sum(x => x.B) == 0, "business wipe: 그 뒤로 예약으로 안 보임");
            foreach (var glitch in new[] { zero, R(B), R(B, Sl("2026-10-15 17:00", 0)) })
            {
                snap = null;
                e = Run(ref snap, out vv, -4, -2, good);
                e.AddRange(Run(ref snap, out vv, 0, 14, glitch));
                e.AddRange(Run(ref snap, out vv, 16, 16, good));
                Ok(e.Count == 0 && snap[B.Id + "|2026-10-15 14:30"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "glitch: 14분 동안 " + glitch.Slots.Count + "칸으로 보였다 돌아오면 알림 없음");
            }
            var oneDay = R(C, Sl("2026-10-16 16:00", 0));
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { C.Id + "|2026-10-15 16:00", 1 }, { C.Id + "|2026-10-15 16:30", 0 }, { C.Id + "|2026-10-16 16:00", 0 } };
            e = Run(ref snap, out vv, 0, 18, oneDay);
            Ok(e.Count == 0, "wipe: 오늘 칸이 통째로 사라지면 1건이어도 20분 기다림");
            Ok(Run(ref snap, out vv, 20, 20, oneDay).Count == 1, "wipe: 20분 뒤 취소");
            var part = R(B, Sl("2026-10-15 14:30", 0), Sl("2026-10-15 15:00", 0), Sl("2026-10-15 16:00", 1));
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { B.Id + "|2026-10-15 14:30", 1 }, { B.Id + "|2026-10-15 15:00", 1 }, { B.Id + "|2026-10-15 16:00", 1 } };
            Ok(Run(ref snap, out vv, 0, 4, part).Count == 2, "hold: 3건 중 2건만 빠지면 4분 뒤 취소");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 2 }, { "^" + A.Id + "|2026-10-15 16:00", 3 } };
            e = Run(ref snap, out vv, 0, 0, R(A, Sl("2026-10-15 16:00", 1, 3)));
            e.AddRange(Run(ref snap, out vv, 2, 18, R(A, Sl("2026-10-15 16:00", 0, 3))));
            Ok(e.Count == 0 && snap["~" + A.Id + "|2026-10-15 16:00"] == M0, "wipe: 2명 → 1명 → 0명이면 처음 줄어든 때부터 20분");
            e = Run(ref snap, out vv, 20, 20, R(A, Sl("2026-10-15 16:00", 0, 3)));
            Ok(e.Count == 1 && e[0].Diff == 2 && e[0].S == 3, "wipe: 취소 한 번에 2명");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 2 }, { "^" + A.Id + "|2026-10-15 16:00", 3 } };
            e = Run(ref snap, out vv, 0, 4, R(A, Sl("2026-10-15 16:00", 1, 3)));
            Ok(e.Count == 1 && e[0].Diff == 1 && e[0].B == 1, "hold: 2명 → 1명은 4분 뒤 취소 1명");

            // 오래 꺼져 있다 켜짐 · 예전 기록 형식 · 처음 보는 강사
            snap = new Dictionary<string, int> { { "@at", M0 - 30 }, { A.Id + "|2026-10-15 16:00", 1 }, { "~" + A.Id + "|2026-10-15 16:00", M0 - 32 } };
            e = D(snap, now, out nn, out vv, R(A, Sl("2026-10-15 16:00", 0)));
            Ok(e.Count == 0 && nn["~" + A.Id + "|2026-10-15 16:00"] == M0, "gap: 오래 꺼져 있었으면 확인을 처음부터");
            snap = new Dictionary<string, int> { { A.Id + "|2026-10-15 15:00", 0 }, { "?" + A.Id + "|2026-10-15 16:00", 1 } };
            e = D(snap, now, out nn, out vv, R(A, Sl("2026-10-15 15:00", 0)));
            Ok(e.Count == 0 && nn[A.Id + "|2026-10-15 16:00"] == 1 && nn["~" + A.Id + "|2026-10-15 16:00"] == M0 && !nn.ContainsKey("?" + A.Id + "|2026-10-15 16:00"), "legacy: 예전 '?' 기록은 확인 중으로 이어받음");
            e = D(snap, now, out nn, out vv, R(A, Sl("2026-10-15 15:00", 0), Sl("2026-10-15 16:00", 1)));
            Ok(e.Count == 0 && nn[A.Id + "|2026-10-15 16:00"] == 1, "legacy: 다시 나타나면 알림 없음");
            Ok(D(new Dictionary<string, int> { { A.Id + "|2026-10-15 15:00", 0 } }, now, out nn, out vv, R(C, Sl("2026-10-15 18:00", 1))).Count == 0, "diff: 처음 보는 강사의 예약은 기준선(알림 없음)");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 16:00", 1 }, { "~" + A.Id + "|2026-10-15 16:00", M0 - 2 }, { "^" + A.Id + "|2026-10-15 16:00", 2 }, { "!" + A.Id + "|2026-10-15 16:00", 1 } };
            D(snap, now, out nn, out vv, new ItemResult { Item = A, Ok = false, Error = "x" });
            Ok(nn.Count == snap.Count && snap.All(kv => nn[kv.Key] == (kv.Key == "@at" ? M0 : kv.Value)), "diff: 조회 실패 → 정원·유령 기록도 그대로");

            // ── 유령(업체가 취소했는데 네이버가 아직 세는 예약)
            int sa, sp;
            Booking.Settle(1, 0, 1, 1, 2, out sa, out sp); Ok(sa == 0 && sp == 1, "settle: 예약 있는 칸 정원 +1 = 업체 취소 → 유령");
            Booking.Settle(1, 0, 1, 0, 2, out sa, out sp); Ok(sa == 0 && sp == 0, "settle: 예약 -1 · 정원 +1 = 취소 한 건");
            Booking.Settle(2, 0, 2, 1, 3, out sa, out sp); Ok(sa == 1 && sp == 0, "settle: 2명 중 예약 -1 · 정원 +1 = 취소 한 건");
            Booking.Settle(1, 1, 2, 1, 2, out sa, out sp); Ok(sa == 0 && sp == 1, "settle: 유령이 있어도 예약 수 감소는 실제 예약부터");
            Booking.Settle(0, 1, 2, 0, 2, out sa, out sp); Ok(sa == 0 && sp == 0, "settle: 유령만 있는 칸의 감소 = 유령 지움");
            Booking.Settle(0, 0, 1, 0, 3, out sa, out sp); Ok(sa == 0 && sp == 0, "settle: 빈 칸 정원 증가 = 아무 일 없음");
            Ok(Booking.Ghost(1, 3) == 1 && Booking.Ghost(1, 2) == 1 && Booking.Ghost(0, 3) == 0 && Booking.Ghost(2, 1) == 0 && Booking.Ghost(3, 2) == 1 && Booking.Ghost(1, 0) == 0, "ghost: 1을 넘는 정원만큼 추정");

            // 신고된 경우(2026-12-16 벨라토익): 예전 기록(네이버 예약 수) → 조용히 0으로, 알림 없음
            var bella = R(B, Sl("2026-10-15 14:00", 0, 3), Sl("2026-10-15 14:30", 1, 3), Sl("2026-10-15 15:00", 1, 2), Sl("2026-10-15 15:30", 0), Sl("2026-10-15 16:00", 1, 2), Sl("2026-10-15 16:30", 0), Sl("2026-10-16 14:00", 1), Sl("2026-10-16 14:30", 0, 3));
            snap = new Dictionary<string, int> { { "@at", M0 - 2 } };
            foreach (var x in bella.Slots) snap[B.Id + "|" + x.T] = x.B;
            e = Run(ref snap, out vv, 0, 60, bella);
            Ok(e.Count == 0, "upgrade: 예전 기록의 유령 → 1시간 동안 알림 없음");
            Ok(snap[B.Id + "|2026-10-15 14:30"] == 0 && snap[B.Id + "|2026-10-15 15:00"] == 0 && snap[B.Id + "|2026-10-15 16:00"] == 0, "upgrade: 유령 칸은 0");
            Ok(snap["!" + B.Id + "|2026-10-15 14:30"] == 1 && snap["^" + B.Id + "|2026-10-15 14:30"] == 3 && !snap.ContainsKey("!" + B.Id + "|2026-10-15 14:00"), "upgrade: 유령·정원 기록");
            Ok(snap[B.Id + "|2026-10-16 14:00"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "upgrade: 내일 실제 예약은 1 그대로");
            var shownBella = Booking.WithView(bella.Slots, vv[B.Id]);
            Ok(shownBella.Where(x => x.T.StartsWith("2026-10-15")).Sum(x => x.B) == 0, "upgrade: 카드에 오늘 0건");
            var s1430 = shownBella.First(x => x.T == "2026-10-15 14:30");
            Ok(s1430.B == 0 && s1430.S == 2 && s1430.Mark == SlotMark.None, "upgrade: 14:30 비어있음 · 실제로 2자리 열림");
            e = D(null, now, out nn, out vv, bella);
            Ok(e.Count == 0 && nn[B.Id + "|2026-10-15 14:30"] == 0 && nn[B.Id + "|2026-10-15 16:00"] == 0 && nn[B.Id + "|2026-10-16 14:00"] == 1, "first run: 유령은 0");
            var bellaBase = nn;
            e = D(bellaBase, Hm(2), out nn, out vv, R(B, bella.Slots.Select(x => x.T == "2026-10-15 14:00" ? Sl(x.T, 1, 3) : x).ToArray()));
            Ok(e.Count == 1 && e[0].Booked && e[0].T == "2026-10-15 14:00" && e[0].Diff == 1 && e[0].B == 1 && e[0].S == 3, "정원 늘어난 빈 칸: 새 예약 알림");
            e = D(bellaBase, Hm(2), out nn, out vv, R(B, bella.Slots.Select(x => x.T == "2026-10-15 14:30" ? Sl(x.T, 2, 3) : x).ToArray()));
            Ok(e.Count == 1 && e[0].T == "2026-10-15 14:30" && e[0].Diff == 1 && e[0].B == 1 && e[0].S == 2, "유령 칸: 새 예약 알림 (2자리 중 1)");
            Ok(nn[B.Id + "|2026-10-15 14:30"] == 1 && nn["!" + B.Id + "|2026-10-15 14:30"] == 1 && vv[B.Id].First(x => x.T == "2026-10-15 14:30").B == 1, "유령 칸: 실제 1 + 유령 1");

            // 업체 취소(1/1 → 1/2) → 4분 뒤 취소, 그 뒤로 0
            var biz = R(A, Sl("2026-10-15 15:00", 1, 2));
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 1 }, { "^" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 2, biz);
            Ok(e.Count == 0 && vv[A.Id][0].Mark == SlotMark.Hold && vv[A.Id][0].B == 1, "업체 취소: '취소 확인 중'");
            e = Run(ref snap, out vv, 4, 4, biz);
            Ok(e.Count == 1 && !e[0].Booked && e[0].Diff == 1 && e[0].B == 0 && e[0].S == 1, "업체 취소: 4분 뒤 취소");
            Ok(snap[A.Id + "|2026-10-15 15:00"] == 0 && snap["!" + A.Id + "|2026-10-15 15:00"] == 1 && snap["^" + A.Id + "|2026-10-15 15:00"] == 2 && !snap.Keys.Any(k => k[0] == '~'), "업체 취소: 유령으로 기록");
            var afterBiz = new Dictionary<string, int>(snap);
            e = Run(ref snap, out vv, 6, 60, biz);
            Ok(e.Count == 0 && Booking.WithView(biz.Slots, vv.ContainsKey(A.Id) ? vv[A.Id] : null)[0].B == 0, "업체 취소: 다시 예약으로 안 보임");
            snap = new Dictionary<string, int>(afterBiz);
            e = Run(ref snap, out vv, 6, 6, R(A, Sl("2026-10-15 15:00", 2, 2)));
            Ok(e.Count == 1 && e[0].Booked && e[0].B == 1 && e[0].S == 1, "업체 취소 뒤 다른 학생 예약: 알림");
            e = Run(ref snap, out vv, 8, 12, biz);
            Ok(e.Count == 1 && !e[0].Booked && e[0].B == 0 && snap[A.Id + "|2026-10-15 15:00"] == 0 && snap["!" + A.Id + "|2026-10-15 15:00"] == 1, "그 학생이 취소: 실제 예약부터 취소로");
            // 예약 수 -1 · 정원 +1 이 함께 = 취소 한 건
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 1 }, { "^" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 4, R(A, Sl("2026-10-15 15:00", 0, 2)));
            Ok(e.Count == 1 && e[0].Diff == 1 && snap[A.Id + "|2026-10-15 15:00"] == 0 && !snap.ContainsKey("!" + A.Id + "|2026-10-15 15:00"), "예약 -1 · 정원 +1: 취소 한 건, 유령 없음");
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 2 }, { "^" + A.Id + "|2026-10-15 15:00", 2 } };
            e = Run(ref snap, out vv, 0, 4, R(A, Sl("2026-10-15 15:00", 1, 3)));
            Ok(e.Count == 1 && e[0].Diff == 1 && snap[A.Id + "|2026-10-15 15:00"] == 1, "2명 중 예약 -1 · 정원 +1: 취소 한 건");
            // 네이버가 나중에 유령을 예약 수에서 뺌(1/2 → 0/2) → 알림·표시 없음
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 0 }, { "^" + A.Id + "|2026-10-15 15:00", 2 }, { "!" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 2, R(A, Sl("2026-10-15 15:00", 0, 2)));
            Ok(e.Count == 0 && !(vv.ContainsKey(A.Id) && vv[A.Id].Any(x => x.Mark != SlotMark.None)), "유령 지움: '취소 확인 중' 없음");
            e = Run(ref snap, out vv, 4, 30, R(A, Sl("2026-10-15 15:00", 0, 2)));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-15 15:00"] == 0 && !snap.ContainsKey("!" + A.Id + "|2026-10-15 15:00") && !snap.Keys.Any(k => k[0] == '~'), "유령 지움: 4분 뒤 조용히 기록");
            e = Run(ref snap, out vv, 32, 32, R(A, Sl("2026-10-15 15:00", 1, 2)));
            Ok(e.Count == 1 && e[0].Booked, "유령 지움: 다음 예약은 알림");
            // 유령 칸 예약 수가 잠깐 0이 됐다 돌아옴 → 유령 유지, 거짓 예약 없음
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 0 }, { "^" + A.Id + "|2026-10-15 15:00", 2 }, { "!" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 2, R(A, Sl("2026-10-15 15:00", 0, 2)));
            e.AddRange(Run(ref snap, out vv, 4, 10, R(A, Sl("2026-10-15 15:00", 1, 2))));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-15 15:00"] == 0 && snap["!" + A.Id + "|2026-10-15 15:00"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "유령 칸 잠깐 0: 거짓 예약 없음");
            // 빈 칸 정원만 늘어남 → 바로 기록, 그 뒤 예약은 알림
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 0 }, { "^" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 0, R(A, Sl("2026-10-15 15:00", 0, 2)));
            Ok(e.Count == 0 && snap["^" + A.Id + "|2026-10-15 15:00"] == 2 && !snap.Keys.Any(k => k[0] == '~'), "빈 칸 정원 증가: 확인 중 없이 기록");
            e = Run(ref snap, out vv, 2, 2, R(A, Sl("2026-10-15 15:00", 1, 2)));
            Ok(e.Count == 1 && e[0].Booked && e[0].S == 2, "빈 칸 정원 증가 뒤 예약: 알림");
            // 예약 있는 칸 정원이 늘었다 4분 안에 돌아옴 → 알림 없음
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 1 }, { "^" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 2, biz);
            e.AddRange(Run(ref snap, out vv, 4, 10, R(A, Sl("2026-10-15 15:00", 1, 1))));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-15 15:00"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "정원이 늘었다 돌아옴: 취소 아님");
            // 유령 칸 정원을 줄임(1/3 → 1/1) → 그대로 0
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { B.Id + "|2026-10-15 14:30", 0 }, { "^" + B.Id + "|2026-10-15 14:30", 3 }, { "!" + B.Id + "|2026-10-15 14:30", 1 } };
            e = Run(ref snap, out vv, 0, 30, R(B, Sl("2026-10-15 14:30", 1, 1)));
            Ok(e.Count == 0 && snap[B.Id + "|2026-10-15 14:30"] == 0 && snap["!" + B.Id + "|2026-10-15 14:30"] == 1 && snap["^" + B.Id + "|2026-10-15 14:30"] == 1, "유령 칸 정원 줄임: 그대로 0");
            Ok(vv[B.Id][0].B == 0 && vv[B.Id][0].S == 0, "유령 칸 정원 줄임: 비어있음 · 열린 자리 없음");
            // 한 번에 새 예약 + 업체 취소(1/1 → 2/2) → 예약은 바로, 취소는 4분 뒤
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-15 15:00", 1 }, { "^" + A.Id + "|2026-10-15 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 0, R(A, Sl("2026-10-15 15:00", 2, 2)));
            Ok(e.Count == 1 && e[0].Booked && vv[A.Id][0].B == 2 && vv[A.Id][0].Mark == SlotMark.Hold, "예약 + 업체 취소 함께: 예약은 바로, 취소는 확인 중");
            e = Run(ref snap, out vv, 2, 4, R(A, Sl("2026-10-15 15:00", 2, 2)));
            Ok(e.Count == 1 && !e[0].Booked && snap[A.Id + "|2026-10-15 15:00"] == 1 && snap["!" + A.Id + "|2026-10-15 15:00"] == 1, "예약 + 업체 취소 함께: 실제 1건 남음");
            // 다른 날 칸: 알림 없이 화면엔 바로, 기록은 20분 뒤 · 잠깐 0이 돼도 유령 유지
            snap = new Dictionary<string, int> { { "@at", M0 - 2 }, { A.Id + "|2026-10-16 15:00", 1 }, { "^" + A.Id + "|2026-10-16 15:00", 1 } };
            e = Run(ref snap, out vv, 0, 0, R(A, Sl("2026-10-16 15:00", 1, 2)));
            Ok(e.Count == 0 && vv[A.Id][0].B == 0 && vv[A.Id][0].Mark == SlotMark.None && snap[A.Id + "|2026-10-16 15:00"] == 1 && snap["~" + A.Id + "|2026-10-16 15:00"] == M0, "내일 업체 취소: 화면엔 바로 0, 기록은 나중에");
            e = Run(ref snap, out vv, 2, 20, R(A, Sl("2026-10-16 15:00", 1, 2)));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-16 15:00"] == 0 && snap["!" + A.Id + "|2026-10-16 15:00"] == 1 && !snap.Keys.Any(k => k[0] == '~'), "내일 업체 취소: 20분 뒤 유령으로 기록");
            e = Run(ref snap, out vv, 22, 30, R(A, Sl("2026-10-16 15:00", 0, 2)));
            e.AddRange(Run(ref snap, out vv, 32, 40, R(A, Sl("2026-10-16 15:00", 1, 2))));
            Ok(e.Count == 0 && snap[A.Id + "|2026-10-16 15:00"] == 0 && snap["!" + A.Id + "|2026-10-16 15:00"] == 1, "내일 유령 칸 잠깐 0: 거짓 예약 없음");
            // 자정: 내일 칸의 확인 중이던 변화가 오늘 칸이 되면 그때 알림
            snap = new Dictionary<string, int> { { "@at", M0 + 716 }, { A.Id + "|2026-10-16 10:00", 1 }, { "^" + A.Id + "|2026-10-16 10:00", 1 } };
            e = D(snap, "2026-10-15 23:58", out nn, out vv, R(A, Sl("2026-10-16 10:00", 0)));
            e.AddRange(D(nn, "2026-10-16 00:00", out nn, out vv, R(A, Sl("2026-10-16 10:00", 0))));
            Ok(e.Count == 0 && vv[A.Id][0].Mark == SlotMark.Hold, "자정: 오늘 칸이 되면 '취소 확인 중'");
            e = D(nn, "2026-10-16 00:02", out nn, out vv, R(A, Sl("2026-10-16 10:00", 0)));
            Ok(e.Count == 1 && !e[0].Booked, "자정: 4분 지켜본 뒤 취소");

            // 화면용 칸 합치기
            var orig = new List<Slot> { Sl("2026-10-15 14:30", 1, 3), Sl("2026-10-15 17:00", 0) };
            var shown = Booking.WithView(orig, new List<Slot>
            {
                new Slot { T = "2026-10-15 14:30", B = 0, S = 2 },
                new Slot { T = "2026-10-15 16:00", B = 1, Mark = SlotMark.Hold },
                new Slot { T = "2026-10-15 13:30", B = 1, Mark = SlotMark.Closed },
            });
            Ok(string.Join(",", shown.Select(x => x.T.Substring(11))) == "13:30,14:30,16:00,17:00", "view: 합쳐서 시각순");
            Ok(shown[1].B == 0 && shown[1].S == 2 && shown[1].Mark == SlotMark.None && shown[2].Mark == SlotMark.Hold && shown[0].Mark == SlotMark.Closed, "view: 실제 예약 수·자리, 확인 중·닫힌 칸 표시");
            Ok(orig[0].B == 1 && orig[0].S == 3 && orig[0].Mark == SlotMark.None && Booking.WithView(orig, null).Count == 2, "view: 원본은 그대로");

            // ── 보안: 여는 주소·시험용 옵션 제한
            Ok(Ui.IsAllowedUrl(Booking.PageUrl("4139011", "2026-10-15")), "url: 네이버 예약 페이지 허용");
            Ok(!Ui.IsAllowedUrl("http://m.booking.naver.com/booking/12"), "url: http 차단");
            Ok(!Ui.IsAllowedUrl("https://m.booking.naver.com.evil.com/x"), "url: 비슷한 도메인 차단");
            Ok(!Ui.IsAllowedUrl("https://m.booking.naver.com:8443/x"), "url: 다른 포트 차단");
            Ok(!Ui.IsAllowedUrl("file:///C:/Windows/System32/calc.exe") && !Ui.IsAllowedUrl("calc.exe") && !Ui.IsAllowedUrl(null), "url: 파일·프로그램 차단");
            Ok(Options.Parse(new[] { "/endpoint:https://evil.example/graphql" }).Endpoint == null, "opt: 외부 endpoint 거부");
            Ok(Options.Parse(new[] { "/endpoint:http://127.0.0.1:8799/graphql" }).Endpoint != null, "opt: 이 PC endpoint 허용(시험용)");
            Ok(Throws(() => Booking.Parse(new string('[', 200) + new string(']', 200))) != null, "parse: 깊은 중첩 거절");

            // ── 카톡 메시지 문구
            var today = "2026-10-15";
            var mk = new Func<bool, string, int, Change>((bk, t, d) => new Change { Booked = bk, Name = "첫토익", T = t, Diff = d, B = 1, S = 1 });
            Ok(Msg.Change(mk(false, "2026-10-15 16:00", 1), today) == "첫토익 16:00 예약자 취소하셨습니다.", "msg: 오늘 취소");
            Ok(Msg.Change(mk(true, "2026-10-15 16:30", 1), today) == "첫토익 16:30 상담예약 있습니다.", "msg: 오늘 예약");
            Ok(Msg.Change(mk(true, "2026-10-16 16:30", 2), today) == "첫토익 10/16(금) 16:30 상담예약 2명 있습니다.", "msg: 다른 날 · 2명");
            Ok(Msg.Change(mk(false, "2026-10-16 16:00", 2), today) == "첫토익 10/16(금) 16:00 예약자 2명 취소하셨습니다.", "msg: 다른 날 취소 2명");
            var daySlots = new List<Slot> { Sl("2026-10-15 16:30", 2), Sl("2026-10-15 16:00", 1), Sl("2026-10-15 17:00", 0), Sl("2026-10-16 10:00", 1) };
            Ok(Msg.Summary("첫토익", today, today, daySlots) == "<첫토익 상담예약자 명단>\r\n16:00 1명\r\n16:30 2명", "msg: 오늘 명단(시각순·빈 칸 제외)");
            Ok(Msg.Summary("첫토익", "2026-10-16", today, daySlots) == "<첫토익 10/16(금) 상담예약자 명단>\r\n10:00 1명", "msg: 다른 날 명단");
            Ok(Msg.Summary("벨라토익", today, today, new List<Slot>()) == "<벨라토익 상담예약자 명단>\r\n예약 없음", "msg: 예약 없음");

            // ── 날짜 표시
            Ok(Kst.When("2026-10-15 15:00") == "10/15(목) 15:00", "kst: 요일 표시");
            Ok(Kst.Day("2026-10-18") == "10/18(일)", "kst: 일요일");

            // ── 기록 저장·읽기
            var dir = Path.Combine(Path.GetTempPath(), "ybm-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var old = Store.Dir;
            Store.Dir = dir;
            try
            {
                Ok(Store.LoadSnap() == null, "store: 기록 없음 → null");
                Store.SaveSnap(next);
                var back = Store.LoadSnap();
                Ok(back != null && back.Count == next.Count && back.All(kv => next[kv.Key] == kv.Value), "store: snap 왕복");
                ch[0].SentAt = new DateTime(2026, 10, 15, 12, 5, 0);
                Store.SaveEvents(ch);
                var evs = Store.LoadEvents();
                Ok(evs[0].SentAt == ch[0].SentAt && !evs[1].SentAt.HasValue, "store: '이미 전송됨' 표시 왕복");
                Store.SaveRosterSent(new[] { "2026-10-15|4139011", "2026-10-14|3736463" }, "2026-10-15");
                var rs = Store.LoadRosterSent("2026-10-15");
                Ok(rs.Count == 1 && rs.Contains("2026-10-15|4139011") && Store.LoadRosterSent("2026-10-16").Count == 0, "store: 아침 명단 '전송됨'은 그날 것만");
                Ok(evs.Count == ch.Count && evs[0].Name == ch[0].Name && evs[0].T == ch[0].T && evs[0].Booked == ch[0].Booked && evs[0].DetectedAt == at, "store: 이력 왕복");
            }
            finally
            {
                Store.Dir = old;
                try { Directory.Delete(dir, true); } catch { }
            }

            Console.WriteLine((fail == 0 ? "OK" : "FAILED") + "  " + pass + " passed, " + fail + " failed");
            return fail == 0 ? 0 : 1;
        }
    }
}
