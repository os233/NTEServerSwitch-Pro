using System;

namespace NTEServerSwitch.Core
{
    /// <summary>
    /// cmdk 风格快速命令面板的纯逻辑模糊匹配评分器。
    /// 返回 -1 表示不匹配；分值越大表示匹配度越高。
    /// </summary>
    public static class CommandPaletteMatcher
    {
        public static int ScoreMatch(string query, params string[] fields)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return 1;
            }

            string q = query.Trim();
            string[] tokens = q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return 1;
            }

            int totalScore = 0;
            for (int t = 0; t < tokens.Length; t++)
            {
                string token = tokens[t];
                int bestForToken = -1;

                if (fields != null)
                {
                    for (int f = 0; f < fields.Length; f++)
                    {
                        string field = fields[f];
                        if (string.IsNullOrEmpty(field))
                        {
                            continue;
                        }

                        // 靠前的字段（如标题）权重更高
                        int fieldBoost = f == 0 ? 40 : (f == 1 ? 20 : 0);
                        int score = ScoreSingleToken(token, field);
                        if (score >= 0)
                        {
                            int weighted = score + fieldBoost;
                            if (weighted > bestForToken)
                            {
                                bestForToken = weighted;
                            }
                        }
                    }
                }

                if (bestForToken < 0)
                {
                    return -1;
                }
                totalScore += bestForToken;
            }

            return totalScore;
        }

        private static int ScoreSingleToken(string token, string field)
        {
            if (string.Equals(field, token, StringComparison.OrdinalIgnoreCase))
            {
                return 200;
            }
            if (field.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            {
                return 140;
            }

            int idx = field.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                // 越靠前、词边界命中的得分越高
                bool wordBoundary = idx == 0 || char.IsWhiteSpace(field[idx - 1]) || field[idx - 1] == '-' || field[idx - 1] == '_' || field[idx - 1] == '·';
                return (wordBoundary ? 110 : 85) - Math.Min(idx, 30);
            }

            // 仅对长度 >= 2 的英文/数字/短词做子序列模糊匹配，避免中文单字误撞
            if (token.Length >= 2)
            {
                int ti = 0;
                int consecutive = 0;
                int bonus = 0;
                int prevMatch = -2;
                for (int fi = 0; fi < field.Length && ti < token.Length; fi++)
                {
                    if (char.ToLowerInvariant(field[fi]) == char.ToLowerInvariant(token[ti]))
                    {
                        if (fi == prevMatch + 1)
                        {
                            consecutive++;
                            bonus += consecutive * 4;
                        }
                        else
                        {
                            consecutive = 0;
                        }
                        prevMatch = fi;
                        ti++;
                    }
                }
                if (ti == token.Length)
                {
                    return 25 + bonus;
                }
            }

            return -1;
        }
    }
}
