using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// Next run time of a pg_cron schedule. pg_cron doesn't store it, so it's computed here the way pg_cron matches:
    /// minute hour day-of-month month day-of-week, with lists, ranges, steps, names, '$' (last day of the month) and the
    /// cron rule that when both day fields are restricted a day matches either. Also '@hourly' style macros and 'N seconds'.
    /// Times are in cron.timezone (GMT unless set).
    /// </summary>
    internal static class CronSchedule
    {
        private static readonly string[] Months = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };
        private static readonly string[] Days = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };

        /// <summary>Next run strictly after <paramref name="now"/>; null when it can't be computed (e.g. @reboot or an invalid schedule).</summary>
        public static DateTime? Next(string schedule, DateTime now, DateTime? lastStart = null)
        {
            var s = (schedule ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return null;

            var sec = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (sec.Length == 2 && (sec[1] == "seconds" || sec[1] == "second") && int.TryParse(sec[0], out var every) && every > 0)
            {
                var basis = lastStart ?? now;
                var n = basis.AddSeconds(every);
                return n > now ? n : now.AddSeconds(1);
            }

            switch (s)
            {
                case "@yearly": case "@annually": s = "0 0 1 1 *"; break;
                case "@monthly": s = "0 0 1 * *"; break;
                case "@weekly": s = "0 0 * * 0"; break;
                case "@daily": case "@midnight": s = "0 0 * * *"; break;
                case "@hourly": s = "0 * * * *"; break;
                case "@reboot": return null;
            }

            var f = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length != 5) return null;
            try
            {
                var minutes = Parse(f[0], 0, 59, null, out _);
                var hours = Parse(f[1], 0, 23, null, out _);
                var lastDom = f[2] == "$";
                var dom = lastDom ? new HashSet<int>() : Parse(f[2], 1, 31, null, out _);
                var months = Parse(f[3], 1, 12, Months, out _, nameBase: 1);
                var dow = Parse(f[4], 0, 7, Days, out _);
                if (dow.Contains(7)) dow.Add(0);   // 7 = Sunday too
                var domStar = f[2] == "*" || f[2] == "?";
                var dowStar = f[4] == "*" || f[4] == "?";

                bool DayMatches(DateTime d)
                {
                    var inDom = lastDom ? d.Day == DateTime.DaysInMonth(d.Year, d.Month) : dom.Contains(d.Day);
                    var inDow = dow.Contains((int)d.DayOfWeek);
                    if (domStar && dowStar) return true;
                    if (domStar) return inDow;
                    if (dowStar) return inDom;
                    return inDom || inDow;   // cron: either day field
                }

                var t = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(1);
                var limit = now.AddYears(5);
                while (t < limit)
                {
                    if (!months.Contains(t.Month)) { t = new DateTime(t.Year, t.Month, 1).AddMonths(1); continue; }
                    if (!DayMatches(t)) { t = t.Date.AddDays(1); continue; }
                    if (!hours.Contains(t.Hour)) { t = t.Date.AddHours(t.Hour + 1); continue; }
                    if (!minutes.Contains(t.Minute)) { t = t.AddMinutes(1); continue; }
                    return t;
                }
            }
            catch (FormatException) { }
            return null;
        }

        private static HashSet<int> Parse(string field, int min, int max, string[] names, out bool star, int nameBase = 0)
        {
            star = field == "*";
            var set = new HashSet<int>();
            foreach (var part in field.Split(','))
            {
                var p = part;
                var step = 1;
                var slash = p.IndexOf('/');
                if (slash >= 0)
                {
                    step = int.Parse(p.Substring(slash + 1), CultureInfo.InvariantCulture);
                    if (step <= 0) throw new FormatException();
                    p = p.Substring(0, slash);
                }
                int lo, hi;
                if (p == "*" || p == "?") { lo = min; hi = max; }
                else if (p.Contains("-"))
                {
                    var r = p.Split('-');
                    lo = Value(r[0], names, nameBase); hi = Value(r[1], names, nameBase);
                }
                else { lo = Value(p, names, nameBase); hi = slash >= 0 ? max : lo; }
                if (lo < min || hi > max || lo > hi) throw new FormatException();
                for (var v = lo; v <= hi; v += step) set.Add(v);
            }
            return set;
        }

        private static int Value(string s, string[] names, int nameBase)
        {
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
            var i = names == null ? -1 : Array.IndexOf(names, s.Length >= 3 ? s.Substring(0, 3) : s);
            if (i < 0) throw new FormatException();
            return i + nameBase;
        }
    }
}
