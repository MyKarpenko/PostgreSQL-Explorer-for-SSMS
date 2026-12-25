using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SsmsPgExplorer.Data
{
    /// <summary>
    /// RFC 4180 reader that keeps PostgreSQL's COPY CSV distinction: an unquoted empty field is NULL (returned as null),
    /// a quoted empty field ("") is an empty string. Quoted fields may span lines.
    /// </summary>
    internal sealed class CsvReader
    {
        private readonly TextReader _r;
        private readonly char _delim, _quote;

        public CsvReader(TextReader reader, char delimiter, char quote = '"') { _r = reader; _delim = delimiter; _quote = quote; }

        /// <summary>Next record, or null at end of input.</summary>
        public string[] Read()
        {
            var fields = new List<string>();
            var sb = new StringBuilder();
            bool quoted = false, inQuotes = false, any = false;
            while (true)
            {
                var c = _r.Read();
                if (c < 0)
                {
                    if (!any && fields.Count == 0) return null;
                    fields.Add(Field(sb, quoted));
                    return fields.ToArray();
                }
                any = true;
                var ch = (char)c;
                if (inQuotes)
                {
                    if (ch == _quote)
                    {
                        if (_r.Peek() == _quote) { _r.Read(); sb.Append(_quote); }
                        else inQuotes = false;
                    }
                    else sb.Append(ch);
                    continue;
                }
                if (ch == _quote && sb.Length == 0 && !quoted) { quoted = inQuotes = true; continue; }
                if (ch == _delim) { fields.Add(Field(sb, quoted)); sb.Clear(); quoted = false; continue; }
                if (ch == '\r') { if (_r.Peek() == '\n') _r.Read(); fields.Add(Field(sb, quoted)); return fields.ToArray(); }
                if (ch == '\n') { fields.Add(Field(sb, quoted)); return fields.ToArray(); }
                sb.Append(ch);
            }
        }

        private static string Field(StringBuilder sb, bool quoted) => sb.Length == 0 && !quoted ? null : sb.ToString();
    }

    internal static class CsvWriter
    {
        /// <summary>One CSV line in PostgreSQL COPY CSV dialect: null = unquoted empty, everything else quoted when needed.</summary>
        public static void WriteRecord(TextWriter w, IList<string> values, char delimiter = ',')
        {
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0) w.Write(delimiter);
                var v = values[i];
                if (v == null) continue;
                if (v.Length == 0 || v.IndexOfAny(new[] { delimiter, '"', '\r', '\n', '\\' }) >= 0 || v == "\\." || char.IsWhiteSpace(v[0]) || char.IsWhiteSpace(v[v.Length - 1]))
                    w.Write("\"" + v.Replace("\"", "\"\"") + "\"");
                else w.Write(v);
            }
            w.Write('\n');
        }
    }
}
