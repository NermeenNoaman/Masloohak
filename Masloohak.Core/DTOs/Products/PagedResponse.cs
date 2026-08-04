using System;
using System.Collections.Generic;

namespace Masloohak.Core.DTOs.Common
{
    public class PagedResponse<T>
    {
        public IEnumerable<T> Items { get; set; } = new List<T>();
        public int TotalCount { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);

        // NEW: lets the frontend know whether another page exists without recomputing it from
        // Page/PageSize/TotalPages itself.
        public bool HasNextPage => Page < TotalPages;
    }
}