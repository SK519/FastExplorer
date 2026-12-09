using System;
using System.Collections.Generic;

namespace FastExplorer.Services
{
    public static class SearchHistoryService
    {
        public const int MaxHistoryCount = 20;

        public static IReadOnlyList<string> GetHistory()
        {
            return ConfigService.Current.SearchHistory ?? new List<string>();
        }

        public static void AddQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return;

            var list = ConfigService.Current.SearchHistory;
            if (list == null)
            {
                list = new List<string>();
                ConfigService.Current.SearchHistory = list;
            }

            string trimmed = query.Trim();
            list.RemoveAll(q => string.Equals(q.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, trimmed);

            if (list.Count > MaxHistoryCount)
            {
                list.RemoveRange(MaxHistoryCount, list.Count - MaxHistoryCount);
            }

            ConfigService.Save();
        }

        public static void RemoveQuery(string query)
        {
            var list = ConfigService.Current.SearchHistory;
            if (list != null && list.RemoveAll(q => string.Equals(q.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
            {
                ConfigService.Save();
            }
        }

        public static void Clear()
        {
            var list = ConfigService.Current.SearchHistory;
            if (list != null && list.Count > 0)
            {
                list.Clear();
                ConfigService.Save();
            }
        }
    }
}
