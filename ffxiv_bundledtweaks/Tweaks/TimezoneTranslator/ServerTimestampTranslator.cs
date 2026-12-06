using Dalamud.Game;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ComplexTweaks.Tweaks;

public sealed class ServerTimestampTranslator {
    public readonly record struct Replacement(int Start, int End, string Text, string Original);

    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const int MaxBindGap = 16;

    // "6:59 a.m. on Dec. 5" / "15:59 Uhr am 27. Nov." / "15h59 le 27 novembre"
    private static readonly Regex TimeBeforeDateConnector = new(@"^\s*,?\s*(?:on|am|le|den)(?:\s+the)?\s*$", Options);
    private static readonly char[] SentenceBreaks = [';', '!', '?', '。', '\n', '\r'];

    private readonly ClientLanguage _language;
    private readonly DateTimeFormatInfo _dtf;
    private readonly TimeZoneInfo _serverTz;
    private readonly Dictionary<string, int> _months;
    private readonly Dictionary<string, int> _weekdays;
    private readonly Regex _timeRegex;
    private readonly Regex _dateRegex;

    public Regex TimeZoneLabel { get; } // PST, MEZ, heure de Paris

    public ServerTimestampTranslator(ClientLanguage language, CultureInfo culture, TimeZoneInfo serverTimeZone) {
        _language = language;
        _dtf = culture.DateTimeFormat;
        _serverTz = serverTimeZone;
        _months = BuildNameLookup(_dtf.MonthNames.Take(12), _dtf.AbbreviatedMonthNames.Take(12), _dtf.MonthGenitiveNames.Take(12), _dtf.AbbreviatedMonthGenitiveNames.Take(12));
        _weekdays = BuildNameLookup(_dtf.DayNames, _dtf.AbbreviatedDayNames);
        _timeRegex = new Regex(TimePattern(), Options);
        _dateRegex = new Regex(DatePattern(), Options);
        TimeZoneLabel = new Regex(TimeZoneLabelPattern(), Options);
    }

    public static IEnumerable<(string Text, Replacement? Replacement)> Split(string text, IReadOnlyList<Replacement> replacements, int start, int end) {
        var pos = start;
        foreach (var r in replacements) {
            if (r.End <= start || r.Start >= end)
                continue;
            if (r.Start >= start) {
                if (r.Start > pos)
                    yield return (text[pos..r.Start], null);
                yield return (r.Text, r);
            }
            pos = Math.Min(r.End, end);
        }
        if (end > pos)
            yield return (text[pos..end], null);
    }

    public List<Replacement> FindReplacements(string text, DateTime utcNow, TimeZoneInfo target) {
        var times = FindTimes(text);
        if (times.Count == 0)
            return [];

        var serverNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), _serverTz);
        var dates = FindDates(Mask(text, times));
        ResolveYears(dates, serverNow);
        Bind(text, times, dates);

        var converted = new List<TimeToken>();
        foreach (var t in times) {
            var day = t.Date?.Resolved ?? serverNow.Date;
            t.Server = day.AddHours(t.Hour).AddMinutes(t.Minute); // AddHours handles 24:00
            if (_serverTz.IsInvalidTime(t.Server)) { // inside a DST gap
                t.Date?.Times.Remove(t);
                continue;
            }
            t.Local = TimeZoneInfo.ConvertTime(t.Server, _serverTz, target);
            converted.Add(t);
        }

        var label = TimeZoneLabel.Match(text) is { Success: true } m ? m.Value : DefaultTimeZoneLabel;
        string Original(TimeToken t) {
            var time = text[t.Start..t.End];
            if (t.Date is not { } d)
                return $"{time} ({label})";
            var date = text[d.Start..d.End];
            return $"{(t.Start < d.Start ? JoinDateTime(time, date) : JoinDateTime(date, time))} ({label})";
        }

        var replacements = new List<Replacement>();
        foreach (var d in dates.Where(d => d.Times.Count > 0))
            replacements.Add(new(d.Start, d.End, RenderDate(d.Times[0].Local.Date, d), Original(d.Times[0])));

        foreach (var t in converted) {
            string rendered;
            if (t.Date is { } d) {
                // the date token itself shows the first bound time's date; only spell the date out again if this time lands on a different day
                rendered = t.Local.Date == d.Times[0].Local.Date ? RenderTime(t) : JoinDateTime(RenderDate(t.Local.Date, d), RenderTime(t));
            }
            else {
                rendered = RenderTime(t);
                var shift = (t.Local.Date - t.Server.Date).Days;
                if (shift != 0)
                    rendered += $" ({shift:+0;-0}d)";
            }
            replacements.Add(new(t.Start, t.End, rendered, Original(t)));
        }

        replacements.Sort((a, b) => a.Start.CompareTo(b.Start));
        return replacements;
    }

    #region Tokens

    private enum Meridiem { None, Dotted, Upper, Lower, Japanese }

    private sealed class TimeToken {
        public int Start, End, Hour, Minute;
        public bool HasMinutes, Uhr, Kanji, Colon;
        public Meridiem Meridiem;
        public DateToken? Date;
        public DateTime Server, Local;
    }

    private sealed class DateToken {
        public int Start, End, Month, Day;
        public int? Year;
        public DateTime Resolved;
        public bool Numeric, MonthFull, Weekday, WeekdayFull, Slash;
        public readonly List<TimeToken> Times = [];
    }

    private List<TimeToken> FindTimes(string text) {
        var list = new List<TimeToken>();
        foreach (Match m in _timeRegex.Matches(text)) {
            int hour, minute = 0;
            var hasMinutes = false;
            var meridiem = Meridiem.None;

            if (m.Groups["noon"].Success) {
                hour = 12;
                meridiem = Meridiem.Dotted;
            }
            else if (m.Groups["midnight"].Success) {
                hour = 0;
                meridiem = Meridiem.Dotted;
            }
            else {
                if (!TryParseDigits(m.Groups["h"].Value, out hour))
                    continue;
                if (m.Groups["min"].Success) {
                    if (!TryParseDigits(m.Groups["min"].Value, out minute))
                        continue;
                    hasMinutes = true;
                }
                else if (m.Groups["half"].Success) {
                    minute = 30;
                    hasMinutes = true;
                }

                if (m.Groups["ap"] is { Success: true, Value: var ap }) {
                    bool pm;
                    if (ap is "午前" or "午後") {
                        if (hour > 12) continue;
                        pm = ap == "午後";
                        meridiem = Meridiem.Japanese;
                    }
                    else {
                        if (hour is < 1 or > 12) continue;
                        pm = char.ToLowerInvariant(ap[0]) == 'p';
                        meridiem = ap.Contains('.') ? Meridiem.Dotted : char.IsUpper(ap[0]) ? Meridiem.Upper : Meridiem.Lower;
                    }
                    hour = hour % 12 + (pm ? 12 : 0);
                }
            }

            if (hour > 24 || minute > 59 || (hour == 24 && minute != 0))
                continue;

            list.Add(new TimeToken {
                Start = m.Index,
                End = m.Index + m.Length,
                Hour = hour,
                Minute = minute,
                HasMinutes = hasMinutes,
                Meridiem = meridiem,
                Uhr = m.Groups["uhr"].Success,
                Kanji = m.Value.Contains('時'),
                Colon = m.Value.Contains(':') || m.Value.Contains('：'),
            });
        }
        return list;
    }

    private static string Mask(string text, List<TimeToken> times) {
        var chars = text.ToCharArray();
        foreach (var t in times)
            Array.Fill(chars, '\u0001', t.Start, t.End - t.Start);
        return new string(chars);
    }

    private List<DateToken> FindDates(string masked) {
        var list = new List<DateToken>();
        foreach (Match m in _dateRegex.Matches(masked)) {
            int month;
            var mon = m.Groups["mon"];
            if (mon.Success) {
                if (!_months.TryGetValue(Normalize(mon.Value), out var index))
                    continue;
                month = index + 1;
            }
            else if (!TryParseDigits(m.Groups["m"].Value, out month))
                continue;

            if (!TryParseDigits(m.Groups["d"].Value, out var day))
                continue;
            int? year = TryParseDigits(m.Groups["y"].Value, out var y) ? y : null;
            if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year ?? 2024, month)) // 2024: allow Feb 29 until the year is known
                continue;

            var wd = m.Groups["wd"];
            list.Add(new DateToken {
                Start = m.Index,
                End = m.Index + m.Length,
                Month = month,
                Day = day,
                Year = year,
                Numeric = !mon.Success,
                MonthFull = mon.Success && IsFullName(mon.Value, _dtf.MonthNames),
                Weekday = wd.Success,
                WeekdayFull = wd.Success && IsFullName(wd.Value, _dtf.DayNames),
                Slash = m.Groups["sep"].Value == "/",
            });
        }
        return list;
    }

    private static void ResolveYears(List<DateToken> dates, DateTime serverNow) {
        foreach (var d in dates.ToList()) {
            int year;
            if (d.Year is { } explicitYear)
                year = explicitYear;
            else if (dates.Where(o => o.Year != null).MinBy(o => Math.Abs(o.Start - d.Start)) is { } anchor) {
                // borrow the year from the closest dated token: "Nov. 27 - Dec. 5, 2025", "Dec. 27 - Jan. 5, 2026"
                year = anchor.Year!.Value;
                var candidate = (d.Month, d.Day).CompareTo((anchor.Month, anchor.Day));
                if (anchor.Start > d.Start && candidate > 0) year--;
                else if (anchor.Start < d.Start && candidate < 0) year++;
            }
            else {
                // no year anywhere: assume the nearest occurrence around now
                year = serverNow.Year;
                if (d.Day <= DateTime.DaysInMonth(year, d.Month)) {
                    var candidate = new DateTime(year, d.Month, d.Day);
                    if (candidate < serverNow.Date.AddDays(-90)) year++;
                    else if (candidate > serverNow.Date.AddDays(270)) year--;
                }
            }

            if (d.Day > DateTime.DaysInMonth(year, d.Month)) {
                dates.Remove(d);
                continue;
            }
            d.Resolved = new DateTime(year, d.Month, d.Day);
        }
    }

    private void Bind(string text, List<TimeToken> times, List<DateToken> dates) {
        var timeBeforeDate = false; // once we've seen "time ... date" ordering, keep preferring the following date
        for (var i = 0; i < times.Count; i++) {
            var t = times[i];
            var prev = dates.LastOrDefault(d => d.End <= t.Start);
            var next = dates.FirstOrDefault(d => d.Start >= t.End);
            if (next != null && i + 1 < times.Count && times[i + 1].Start < next.Start)
                next = null;
            var nextGap = next != null ? CleanGap(text, t.End, next.Start) : string.Empty;

            DateToken? bound;
            if (next != null && TimeBeforeDateConnector.IsMatch(nextGap)) {
                bound = next;
                timeBeforeDate = true;
            }
            else if (next != null && timeBeforeDate && IsShortGap(nextGap))
                bound = next;
            else if (prev != null)
                bound = prev; // "Nov. 27 from 0:00 to 8:00" -> both use Nov. 27
            else if (next != null && IsShortGap(nextGap)) {
                bound = next;
                timeBeforeDate = true;
            }
            else
                bound = null;

            t.Date = bound;
            bound?.Times.Add(t);
        }
    }

    private string CleanGap(string text, int start, int end) {
        var gap = TimeZoneLabel.Replace(text[start..end], string.Empty);
        return gap.Replace("(", "").Replace(")", "").Replace("（", "").Replace("）", "");
    }

    private static bool IsShortGap(string gap)
        => gap.Trim().Length <= MaxBindGap && !gap.Any(char.IsDigit) && gap.IndexOfAny(SentenceBreaks) < 0;

    #endregion

    #region Patterns

    private string TimePattern() => _language switch {
        ClientLanguage.Japanese =>
            @"(?<ap>午前|午後)?(?<![\d:：])(?:(?<h>\d{1,2})[:：](?<min>\d{2})(?!\d)|(?<h>\d{1,2})時(?:(?<min>\d{1,2})分|(?<half>半))?)",
        ClientLanguage.German =>
            @"(?<![\d:.])(?:(?<h>\d{1,2})[:.](?<min>\d{2})\s?(?<uhr>Uhr)\b|(?<h>\d{1,2}):(?<min>\d{2})(?!\d)(?:\s?(?<uhr>Uhr)\b)?|(?<h>\d{1,2})\s?(?<uhr>Uhr)\b)",
        ClientLanguage.French =>
            @"(?<![\d:.])(?:(?<h>\d{1,2})\s?h(?:\s?(?<min>\d{2}))?(?![\p{L}\d])|(?<h>\d{1,2}):(?<min>\d{2})(?!\d))",
        _ =>
            @"(?<![\d:.])(?:(?<h>\d{1,2})(?::(?<min>\d{2}))?\s?(?<ap>[ap]\.?\s?m\b\.?)|(?<h>\d{1,2}):(?<min>\d{2})(?!\d))|\b(?:12\s?)?(?:(?<noon>noon)|(?<midnight>midnight))\b",
    };

    private string DatePattern() {
        if (_language == ClientLanguage.Japanese)
            return @"(?<!\d)(?:(?<y>\d{4})\s*[年/\-.]\s*)?(?<m>\d{1,2})\s*(?<sep>月|/)\s*(?<d>\d{1,2})(?:\s*日)?(?!\d)(?:\s*[（(]\s*(?<wd>[月火水木金土日])(?:曜日?)?\s*[)）])?";

        var mon = $@"(?<mon>{Alternation(_months.Keys)})(?!\p{{L}})\.?";
        var wd = $@"(?:(?<wd>{Alternation(_weekdays.Keys)})(?!\p{{L}})\.?,?\s*)?";
        const string ord = @"(?:st|nd|rd|th|er)?";
        const string year = @"(?:,?\s*(?<y>\d{4})(?!\d))?";
        // both orders for every language: "Nov. 27, 2025" / "27. Nov. 2025" / "27 novembre 2025" / "27th of November"
        var textual = $@"{mon}\s*(?<d>\d{{1,2}}){ord}(?![\d\p{{L}}]){year}|(?<d>\d{{1,2}}){ord}\.?\s*(?:of\s+)?{mon}{year}";
        var numeric = _language switch {
            ClientLanguage.German => @"(?<d>\d{1,2})\.(?<m>\d{1,2})\.(?:\s?(?<y>\d{4})(?!\d))?",
            ClientLanguage.French => @"(?<d>\d{1,2})/(?<m>\d{1,2})(?:/(?<y>\d{4}))?(?![\d/])",
            _ => @"(?<m>\d{1,2})/(?<d>\d{1,2})(?:/(?<y>\d{4}))?(?![\d/])",
        };
        const string iso = @"(?<y>\d{4})[-/](?<m>\d{1,2})[-/](?<d>\d{1,2})(?!\d)";
        return $@"(?<![\p{{L}}\d.])(?:{iso}|{wd}(?:{textual}|{numeric}))";
    }

    // used in the "original" text when the notice itself doesn't name the zone (jp usually doesn't)
    private string DefaultTimeZoneLabel => _language switch {
        ClientLanguage.Japanese => "JST",
        ClientLanguage.German => "MEZ",
        ClientLanguage.French => "heure de Paris",
        _ => "PT",
    };

    private string TimeZoneLabelPattern() => _language switch {
        ClientLanguage.Japanese => @"\bJST\b|日本時間",
        ClientLanguage.German => @"\b(?:MEZ|MESZ|CET|CEST)\b",
        ClientLanguage.French => @"heure\s(?:normale\s|avancée\s|d['’]été\s|d['’]hiver\s)?de\sParis|\b(?:CET|CEST|HNEC|HAEC)\b",
        _ => @"\b(?:P[SD]?T|Pacific(?:\s(?:Standard|Daylight))?\sTime)\b",
    };

    #endregion

    #region Rendering

    private string RenderTime(TimeToken t) {
        var h = t.Local.Hour;
        var m = t.Local.Minute;
        var showMinutes = t.HasMinutes || m != 0;

        switch (_language) {
            case ClientLanguage.Japanese:
                var prefix = string.Empty;
                if (t.Meridiem == Meridiem.Japanese) {
                    prefix = h >= 12 ? "午後" : "午前";
                    h %= 12;
                }
                return t.Kanji ? $"{prefix}{h}時{(showMinutes ? $"{m}分" : "")}" : $"{prefix}{h}:{m:00}";
            case ClientLanguage.German:
                return showMinutes ? $"{h}:{m:00}{(t.Uhr ? " Uhr" : "")}" : $"{h} Uhr";
            case ClientLanguage.French:
                return t.Colon ? $"{h}:{m:00}" : showMinutes ? $"{h}h{m:00}" : $"{h}h";
            default:
                if (t.Meridiem == Meridiem.None)
                    return $"{h}:{m:00}";
                var pm = h >= 12;
                var h12 = h % 12 == 0 ? 12 : h % 12;
                var ap = t.Meridiem switch {
                    Meridiem.Upper => pm ? "PM" : "AM",
                    Meridiem.Lower => pm ? "pm" : "am",
                    _ => pm ? "p.m." : "a.m.",
                };
                return showMinutes ? $"{h12}:{m:00} {ap}" : $"{h12} {ap}";
        }
    }

    private string RenderDate(DateTime date, DateToken style) {
        var year = style.Year != null;
        var dow = (int)date.DayOfWeek;
        var month = style.MonthFull ? _dtf.MonthNames[date.Month - 1] : Abbreviate(_dtf.AbbreviatedMonthNames[date.Month - 1], _dtf.MonthNames[date.Month - 1]);
        var weekday = style.WeekdayFull ? _dtf.DayNames[dow] : Abbreviate(_dtf.AbbreviatedDayNames[dow], _dtf.DayNames[dow]);

        switch (_language) {
            case ClientLanguage.Japanese:
                var core = style.Slash
                    ? $"{(year ? $"{date.Year}/" : "")}{date.Month}/{date.Day}"
                    : $"{(year ? $"{date.Year}年" : "")}{date.Month}月{date.Day}日";
                return style.Weekday ? $"{core}（{_dtf.AbbreviatedDayNames[dow]}）" : core;
            case ClientLanguage.German:
                return (style.Weekday ? $"{weekday}, " : "") + (style.Numeric
                    ? $"{date.Day:00}.{date.Month:00}.{(year ? date.Year.ToString() : "")}"
                    : $"{date.Day}. {month}{(year ? $" {date.Year}" : "")}");
            case ClientLanguage.French:
                return (style.Weekday ? $"{weekday} " : "") + (style.Numeric
                    ? $"{date.Day:00}/{date.Month:00}{(year ? $"/{date.Year}" : "")}"
                    : $"{(date.Day == 1 ? "1er" : date.Day.ToString())} {month}{(year ? $" {date.Year}" : "")}");
            default:
                return (style.Weekday ? $"{weekday}, " : "") + (style.Numeric
                    ? $"{date.Month}/{date.Day}{(year ? $"/{date.Year}" : "")}"
                    : $"{month} {date.Day}{(year ? $", {date.Year}" : "")}");
        }
    }

    private string JoinDateTime(string date, string time) => _language == ClientLanguage.Japanese ? $"{date}{time}" : $"{date} {time}";

    private static string Abbreviate(string abbreviation, string full) {
        var a = abbreviation.TrimEnd('.');
        return string.Equals(a, full, StringComparison.OrdinalIgnoreCase) ? full : $"{a}.";
    }

    #endregion

    #region Helpers

    // every unambiguous prefix (3+ chars) of each name, plus the exact names, so "Sep", "Sept", "Sept." and "September" all resolve
    private static Dictionary<string, int> BuildNameLookup(params IEnumerable<string>[] nameLists) {
        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exact = new List<(string Name, int Index)>();

        foreach (var list in nameLists) {
            var index = 0;
            foreach (var raw in list) {
                var name = Normalize(raw);
                if (name.Length > 0) {
                    exact.Add((name, index));
                    for (var len = 3; len < name.Length; len++) {
                        var key = name[..len];
                        if (lookup.TryGetValue(key, out var existing) && existing != index)
                            ambiguous.Add(key);
                        else
                            lookup[key] = index;
                    }
                }
                index++;
            }
        }

        foreach (var key in ambiguous)
            lookup.Remove(key);
        foreach (var (name, index) in exact)
            lookup[name] = index;
        return lookup;
    }

    private static string Alternation(IEnumerable<string> keys)
        => string.Join("|", keys.OrderByDescending(k => k.Length).Select(Regex.Escape));

    private static string Normalize(string name) => name.Trim().TrimEnd('.');

    private static bool IsFullName(string value, string[] names)
        => names.Any(n => n.Length > 0 && string.Equals(Normalize(n), Normalize(value), StringComparison.OrdinalIgnoreCase));

    private static bool TryParseDigits(string s, out int value) {
        value = 0;
        if (s.Length == 0)
            return false;
        foreach (var c in s) {
            var digit = (int)char.GetNumericValue(c);
            if (digit is < 0 or > 9)
                return false;
            value = value * 10 + digit;
        }
        return true;
    }

    #endregion
}
