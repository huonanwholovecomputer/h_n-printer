using System.Text;

namespace Hn.Documents.Generation;

/// <summary>简单 RFC 4180 风格 CSV 解析：支持引号字段、字段内换行、双引号转义；忽略完全空白的行。</summary>
internal static class CsvTextParser
{
    /// <summary>把 CSV 文本解析为行/字段列表；未闭合的引号按读到末尾容错处理。</summary>
    public static List<List<string>> Parse(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;
        var rowHasContent = false;

        void EndField()
        {
            row.Add(field.ToString());
            field.Clear();
            fieldStarted = false;
            rowHasContent = true;
        }

        void EndRow()
        {
            if (!rowHasContent && row.Count == 0 && field.Length == 0 && !fieldStarted)
            {
                // 完全空白的行（例如文件末尾换行、空行）不产生记录。
                return;
            }

            EndField();
            rows.Add(row);
            row = new List<string>();
            rowHasContent = false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"' && field.Length == 0)
            {
                inQuotes = true;
                fieldStarted = true;
                rowHasContent = true;
            }
            else if (ch == delimiter)
            {
                EndField();
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                EndRow();
            }
            else
            {
                field.Append(ch);
                fieldStarted = true;
                rowHasContent = true;
            }
        }

        if (fieldStarted || field.Length > 0 || row.Count > 0 || rowHasContent)
        {
            EndRow();
        }

        // 去掉首单元格的 UTF-8 BOM，避免表头首字出现不可见字符。
        if (rows.Count > 0 && rows[0].Count > 0)
        {
            rows[0][0] = rows[0][0].TrimStart('\uFEFF');
        }

        return rows;
    }
}
