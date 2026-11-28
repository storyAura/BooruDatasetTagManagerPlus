using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace BooruDatasetTagManager
{
    public class AllTagsList : CollectionBase, IBindingListView//, IBindingList
    {
        private ListChangedEventArgs resetEvent = new ListChangedEventArgs(ListChangedType.Reset, -1);
        private ListChangedEventHandler onListChanged;
        private ListSortDescriptionCollection sortDescriptions = new ListSortDescriptionCollection();
        private List<AllTagsItem> tagsList = new List<AllTagsItem>();
        private readonly Dictionary<string, AllTagsItem> tagIndex = new Dictionary<string, AllTagsItem>(StringComparer.Ordinal);
        private readonly object translationSync = new object();
        private Task translationTask = Task.CompletedTask;
        private int batchUpdateDepth = 0;
        private bool batchDirty = false;

        private string filterText = string.Empty;
        private bool filterByCount = false;
        private int filterTagsCount = 0;

        // "Only tags the current image does not have" mode: the provider
        // returns the tag texts of the currently selected image(s), and every
        // tag present there is hidden from the visible list.
        private bool filterMissingOnly = false;
        private Func<IEnumerable<string>> filterMissingProvider;

        private bool _isSorted = false;
        private PropertyDescriptor _propertyDescriptor;
        private ListSortDirection _sortDirection = ListSortDirection.Ascending;

        public AllTagsItem this[int index]
        {
            get
            {
                return (AllTagsItem)(List[index]);
            }
            set
            {
                List[index] = value;
            }
        }

        public AllTagsList() : base()
        {
        }


        public Task TranslateAllTags()
        {
            return TranslateAllAsync();
        }

        public bool IsFilterByCount() => filterByCount;

        public bool IsFilterMissingOnly() => filterMissingOnly;

        /// <summary>
        /// Shows only tags the current image(s) do NOT have. The provider is
        /// called every time the visible list is rebuilt, so switching images
        /// with the mode on re-evaluates automatically. Passing null (or
        /// enabled = false) restores the unfiltered view and composes with the
        /// text and category filters (logical AND).
        /// </summary>
        public void SetFilterMissingOnly(bool enabled, Func<IEnumerable<string>> tagsProvider)
        {
            bool newState = enabled && tagsProvider != null;
            bool changed = newState != filterMissingOnly || tagsProvider != filterMissingProvider;
            filterMissingOnly = newState;
            filterMissingProvider = newState ? tagsProvider : null;
            if (!changed && newState)
            {
                // Same delegate, but the underlying image may have changed.
                if (batchUpdateDepth > 0)
                    batchDirty = true;
                else
                {
                    UpdateFilter();
                    OnListChanged(resetEvent);
                }
                return;
            }
            if (batchUpdateDepth > 0)
            {
                batchDirty = true;
                return;
            }
            RebuildVisibleList();
            OnListChanged(resetEvent);
        }

        /// <summary>
        /// Snapshot of the tags the current image(s) already have. Deliberately
        /// uncached: the bound image's tag list can change at any moment, and a
        /// stale snapshot would leave an added tag visible in "missing only"
        /// mode. One pass over the selected image's tags per rebuild is cheap.
        /// </summary>
        private HashSet<string> GetMissingExcludedTags()
        {
            if (!filterMissingOnly || filterMissingProvider == null)
                return null;

            HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                IEnumerable<string> tags = filterMissingProvider();
                if (tags != null)
                {
                    foreach (string tag in tags)
                    {
                        if (string.IsNullOrWhiteSpace(tag))
                            continue;
                        result.Add(tag.Trim());
                    }
                }
            }
            catch
            {
                // A disposed/rebuilding selection must never break the grid.
            }
            return result;
        }

        /// <summary>
        /// Drops every tag so the list can be rebuilt for a new scope (e.g. an
        /// active dataset folder). Call inside <see cref="BeginBatchUpdate"/> so
        /// the bound grid sees a single reset instead of thousands of events.
        /// </summary>
        public void ResetAllTags()
        {
            tagsList.Clear();
            tagIndex.Clear();
            InnerList.Clear();
            if (batchUpdateDepth > 0)
                batchDirty = true;
            else
                OnListChanged(resetEvent);
        }


        public Task TranslateAllAsync()
        {
            return TranslateAllAsync(
                Program.TransManager.TranslateAsync,
                Program.TransManager.TryGetLocalTranslation);
        }

        public Task TranslateAllAsync(Func<string, Task<string>> translateAsync)
        {
            return TranslateAllAsync(translateAsync, tryGetLocalTranslation: null);
        }

        public Task TranslateAllAsync(
            Func<string, Task<string>> translateAsync,
            Func<string, string> tryGetLocalTranslation)
        {
            if (translateAsync == null)
                throw new ArgumentNullException(nameof(translateAsync));

            lock (translationSync)
            {
                if (!translationTask.IsCompleted)
                    return translationTask;

                translationTask = TranslatePendingAsync(translateAsync, tryGetLocalTranslation);
                return translationTask;
            }
        }

        private async Task TranslatePendingAsync(
            Func<string, Task<string>> translateAsync,
            Func<string, string> tryGetLocalTranslation)
        {
            while (true)
            {
                var pending = tagsList
                    .Where(item => item.IsNeedTranslate())
                    .Select(item => new KeyValuePair<AllTagsItem, string>(item, item.Tag))
                    .ToList();

                if (pending.Count == 0)
                    return;

                var remaining = pending;
                if (tryGetLocalTranslation != null)
                {
                    var localHits = new List<(AllTagsItem Item, string Tag, string Result)>();
                    remaining = new List<KeyValuePair<AllTagsItem, string>>();
                    foreach (var entry in pending)
                    {
                        string local = null;
                        if (!string.IsNullOrEmpty(entry.Value))
                        {
                            try
                            {
                                local = tryGetLocalTranslation(entry.Value);
                            }
                            catch
                            {
                            }
                        }

                        if (!string.IsNullOrEmpty(local))
                            localHits.Add((entry.Key, entry.Value, local));
                        else
                            remaining.Add(entry);
                    }

                    // Paint dictionary / cache hits immediately so the
                    // translation column is not blank while leftovers wait
                    // on network translators.
                    ApplyTranslationResults(localHits);
                    if (remaining.Count == 0)
                        continue;
                }

                // Translate leftovers on the thread pool: with the old inline
                // loop every per-tag await hopped back to the UI thread, so a
                // folder-scope rebuild with translation enabled stuttered the
                // whole window. (TranslationManager is internally locked, so
                // a background worker is safe.)
                var results = await Task.Run(async () =>
                {
                    var translated = new List<(AllTagsItem Item, string Tag, string Result)>(remaining.Count);
                    foreach (var entry in remaining)
                    {
                        string result = string.Empty;
                        if (!string.IsNullOrEmpty(entry.Value))
                        {
                            try
                            {
                                result = await translateAsync(entry.Value).ConfigureAwait(false) ?? string.Empty;
                            }
                            catch
                            {
                                result = string.Empty;
                            }
                        }
                        translated.Add((entry.Key, entry.Value, result));
                    }
                    return translated;
                });

                ApplyTranslationResults(results);
            }
        }

        private void ApplyTranslationResults(List<(AllTagsItem Item, string Tag, string Result)> results)
        {
            if (results == null || results.Count == 0)
                return;

            bool applied = false;
            foreach ((AllTagsItem item, string tag, string result) in results)
            {
                if (tagIndex.TryGetValue(tag, out var current)
                    && ReferenceEquals(current, item)
                    && current.Tag == tag)
                {
                    current.SetTranslation(result);
                    applied = true;
                }
            }

            if (!applied)
                return;

            if (batchUpdateDepth > 0)
                batchDirty = true;
            else
                OnListChanged(resetEvent);
        }

        public IDisposable BeginBatchUpdate()
        {
            batchUpdateDepth++;
            return new BatchUpdateScope(this);
        }

        private void EndBatchUpdate()
        {
            if (batchUpdateDepth == 0)
                return;

            batchUpdateDepth--;
            if (batchUpdateDepth != 0 || !batchDirty)
                return;

            SortTagIndex();
            RebuildVisibleList();
            batchDirty = false;
            OnListChanged(resetEvent);
        }

        // Category-grouped default ordering (null = plain alphabetical). The
        // same comparison drives sorted inserts, so grid rows and the direct
        // List-index searches stay 1:1.
        private Func<string, int> categoryRank;

        // Semantic-category filter (null = every category). Independent of the
        // text/count filters so clearing one never silently drops the other.
        private Func<string, bool> categoryFilter;

        /// <summary>
        /// Shows only tags matching <paramref name="predicate"/> (the all-tags
        /// category dropdown); null shows every category again. Combines with
        /// the text and count filters (logical AND).
        /// </summary>
        public void SetCategoryFilter(Func<string, bool> predicate)
        {
            categoryFilter = predicate;
            if (batchUpdateDepth > 0)
            {
                batchDirty = true;
                return;
            }
            RebuildVisibleList();
            OnListChanged(resetEvent);
        }

        /// <summary>
        /// Turns category-grouped ordering of the default (no header sort)
        /// view on or off; explicit column-header sorts stay untouched.
        /// </summary>
        public void SetCategorySort(Func<string, int> rankOf)
        {
            categoryRank = rankOf;
            if (batchUpdateDepth > 0)
            {
                batchDirty = true;
                return;
            }
            SortTagIndex();
            RebuildVisibleList();
            OnListChanged(resetEvent);
        }

        private int CompareByDefault(AllTagsItem x, AllTagsItem y)
        {
            if (categoryRank != null)
            {
                int byRank = categoryRank(x.Tag).CompareTo(categoryRank(y.Tag));
                if (byRank != 0)
                    return byRank;
            }
            return x.Tag.CompareTo(y.Tag);
        }

        private void SortTagIndex()
        {
            if (_propertyDescriptor == null)
            {
                tagsList.Sort(CompareByDefault);
            }
            else if (_propertyDescriptor.Name == "Tag" && _sortDirection == ListSortDirection.Ascending)
            {
                tagsList.Sort(new SortByTagNameTIAscending());
            }
            else if (_propertyDescriptor.Name == "Tag")
            {
                tagsList.Sort(new SortByTagNameTIDescending());
            }
            else if (_propertyDescriptor.Name == "Count" && _sortDirection == ListSortDirection.Ascending)
            {
                tagsList.Sort(new SortByCountTIAscending());
            }
            else if (_propertyDescriptor.Name == "Count")
            {
                tagsList.Sort(new SortByCountTIDescending());
            }
        }

        private void RebuildVisibleList()
        {
            InnerList.Clear();
            foreach (var item in tagsList)
            {
                if (CheckCurrentFilter(item))
                    InnerList.Add(item);
            }
        }

        private bool CheckCurrentFilter(AllTagsItem item)
        {
            if (filterByCount && item.Count != filterTagsCount)
                return false;
            if (categoryFilter != null && !categoryFilter(item.Tag))
                return false;
            if (!CheckFilterOnTag(item, filterText))
                return false;
            if (filterMissingOnly)
            {
                HashSet<string> excluded = GetMissingExcludedTags();
                if (excluded != null && excluded.Contains(item.Tag))
                    return false;
            }
            return true;
        }

        public void AddTag(string tag)
        {
            if (tagIndex.TryGetValue(tag, out var existing))
            {
                existing.Count++;
                if (batchUpdateDepth > 0)
                {
                    batchDirty = true;
                }
                else if (_isSorted && _propertyDescriptor.Name == "Count")
                {
                    ((IBindingListView)this).ApplySort(_propertyDescriptor, _sortDirection);
                }
            }
            else
            {
                var tagItem = new AllTagsItem(tag);
                tagIndex[tag] = tagItem;
                if (batchUpdateDepth > 0)
                {
                    tagItem.Parent = this;
                    tagsList.Add(tagItem);
                    if (CheckCurrentFilter(tagItem))
                        List.Add(tagItem);
                    batchDirty = true;
                }
                else
                {
                    AddWithSortingInternal(tagsList, tagItem);
                    if (CheckCurrentFilter(tagItem))
                        AddWithSortingInternal(List, tagItem);
                }
            }
        }

        public void RemoveTag(string tag, bool allTags = false)
        {
            if (tagIndex.TryGetValue(tag, out var item))
            {
                if (allTags)
                {
                    tagsList.Remove(item);
                    tagIndex.Remove(tag);
                    if (List.Contains(item))
                        List.Remove(item);
                }
                else
                {
                    if (item.Count > 1)
                    {
                        item.Count--;
                        if (batchUpdateDepth == 0 && _isSorted && _propertyDescriptor.Name == "Count")
                        {
                            ((IBindingListView)this).ApplySort(_propertyDescriptor, _sortDirection);
                        }
                    }
                    else
                    {
                        tagsList.Remove(item);
                        tagIndex.Remove(tag);
                        if (List.Contains(item))
                            List.Remove(item);
                    }
                }

                if (batchUpdateDepth > 0)
                    batchDirty = true;
            }
        }

        public void ChangeTag(string oldTag, string newTag)
        {
            RemoveTag(oldTag);
            AddTag(newTag);
        }

        public string[] GetAllTagsList()
        {
            return tagsList.Select(x => x.Tag).ToArray();
        }

        private void AddWithSortingInternal(IList lst, AllTagsItem item)
        {
            item.Parent = this;
            if (lst.Count == 0)
            {
                lst.Add(item);
            }
            else
            {
                for (int i = 0; i < lst.Count; i++)
                {
                    int compareResult = 0;
                    if (_propertyDescriptor == null)
                        compareResult = CompareByDefault(item, (AllTagsItem)lst[i]);
                    else if (_propertyDescriptor.Name == "Tag" && _sortDirection == ListSortDirection.Ascending)
                        compareResult = item.Tag.CompareTo(((AllTagsItem)lst[i]).Tag);
                    else if (_propertyDescriptor.Name == "Tag" && _sortDirection == ListSortDirection.Descending)
                        compareResult = ((AllTagsItem)lst[i]).Tag.CompareTo(item.Tag);
                    else if (_propertyDescriptor.Name == "Count" && _sortDirection == ListSortDirection.Ascending)
                    {
                        compareResult = item.Count.CompareTo(((AllTagsItem)lst[i]).Count);
                        if (compareResult == 0)
                        {
                            compareResult = item.Tag.CompareTo(((AllTagsItem)lst[i]).Tag);
                        }
                    }
                    else if (_propertyDescriptor.Name == "Count" && _sortDirection == ListSortDirection.Descending)
                    {
                        compareResult = ((AllTagsItem)lst[i]).Count.CompareTo(item.Count);
                        if (compareResult == 0)
                        {
                            compareResult = item.Tag.CompareTo(((AllTagsItem)lst[i]).Tag);
                        }
                    }
                    if (compareResult < 0)
                    {
                        lst.Insert(i, item);
                        return;
                    }
                }
                lst.Add(item);
            }
        }

        //public int Add(AllTagsItem item)
        //{
        //    item.Parent = this;
        //    int res = List.Add(item);
        //    return res;
        //}

        /// <summary>
        /// List<AllTagsItem> tagsList
        /// </summary>
        /// <param name="tag"></param>
        /// <returns></returns>
        public int IndexOfTagsList(string tag)
        {
            if (!tagIndex.TryGetValue(tag, out var item))
                return -1;
            return tagsList.IndexOf(item);
        }
        /// <summary>
        /// internal List
        /// </summary>
        /// <param name="tag"></param>
        /// <returns></returns>
        public int IndexOfList(string tag)
        {
            if (!tagIndex.TryGetValue(tag, out var item))
                return -1;
            return List.IndexOf(item);
        }

        public int FindTagStartWith(string tag)
        {
            for (int i = 0; i < List.Count; i++)
            {
                if (((AllTagsItem)List[i]).Tag.StartsWith(tag))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Case-insensitive search used by the All Tags search box. Scans from
        /// <paramref name="startIndex"/> and wraps around; a prefix match wins
        /// over the first substring match.
        /// </summary>
        public int FindTagBestMatch(string text, int startIndex)
        {
            return FindTagBestMatch(text, startIndex, null);
        }

        /// <summary>
        /// Match priority: tag prefix > tag substring > translation substring >
        /// alias hit. <paramref name="aliasTags"/> carries English tags resolved
        /// from the Chinese CSV dictionary so typing Chinese finds their rows.
        /// </summary>
        public int FindTagBestMatch(string text, int startIndex, ISet<string> aliasTags)
        {
            int count = List.Count;
            if (string.IsNullOrEmpty(text) || count == 0)
                return -1;
            startIndex = ((startIndex % count) + count) % count;
            int containsMatch = -1;
            int translationMatch = -1;
            int aliasMatch = -1;
            for (int offset = 0; offset < count; offset++)
            {
                int i = (startIndex + offset) % count;
                var item = (AllTagsItem)List[i];
                string tag = item.Tag;
                if (tag == null)
                    continue;
                if (tag.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                    return i;
                if (containsMatch == -1 && tag.Contains(text, StringComparison.OrdinalIgnoreCase))
                    containsMatch = i;
                if (translationMatch == -1 && !string.IsNullOrEmpty(item.Translation)
                    && item.Translation.Contains(text, StringComparison.OrdinalIgnoreCase))
                    translationMatch = i;
                if (aliasMatch == -1 && aliasTags != null && aliasTags.Contains(tag))
                    aliasMatch = i;
            }
            if (containsMatch != -1)
                return containsMatch;
            if (translationMatch != -1)
                return translationMatch;
            return aliasMatch;
        }

        private bool CheckFilterOnTag(AllTagsItem tagsItem, string filter)
        {
            if (filterText == string.Empty)
                return true;
            if (tagsItem.Tag.Contains(filter))
                return true;
            return false;
        }

        public void SetFilterByCount(int tagsCount)
        {
            filterTagsCount = tagsCount;
            filterByCount = true;
            // The two count/missing modes are exclusive: switching to the
            // "common tags" view must not leave a hidden missing-only filter.
            filterMissingOnly = false;
            filterMissingProvider = null;
            UpdateFilter();
        }

        public void UpdateFilter()
        {
            // One shared predicate for every filter dimension (count, category,
            // text, "missing in current image") so the visible list always
            // matches what AddTag admits.
            foreach (var item in tagsList)
            {
                if (CheckCurrentFilter(item))
                {
                    if (!List.Contains(item))
                        AddWithSortingInternal(List, item);
                }
                else
                {
                    if (List.Contains(item))
                        List.Remove(item);
                }
            }
        }

        protected virtual void OnListChanged(ListChangedEventArgs ev)
        {
            if (batchUpdateDepth > 0)
            {
                batchDirty = true;
                return;
            }
            if (onListChanged != null)
            {
                onListChanged(this, ev);
            }
        }

        protected override void OnClearComplete()
        {
            OnListChanged(resetEvent);
        }

        protected override void OnInsertComplete(int index, object value)
        {
            AllTagsItem c = (AllTagsItem)value;
            c.Parent = this;
            OnListChanged(new ListChangedEventArgs(ListChangedType.ItemAdded, index));
        }

        protected override void OnRemoveComplete(int index, object value)
        {
            AllTagsItem c = (AllTagsItem)value;
            c.Parent = this;
            OnListChanged(new ListChangedEventArgs(ListChangedType.ItemDeleted, index));
        }

        protected override void OnSetComplete(int index, object oldValue, object newValue)
        {
            if (oldValue != newValue)
            {
                AllTagsItem olddata = (AllTagsItem)oldValue;
                AllTagsItem newdata = (AllTagsItem)newValue;

                olddata.Parent = null;
                newdata.Parent = this;

                OnListChanged(new ListChangedEventArgs(ListChangedType.ItemChanged, index));
            }
        }

        internal void AllTagsItemChanged(AllTagsItem tag)
        {
            int index = List.IndexOf(tag);
            OnListChanged(new ListChangedEventArgs(ListChangedType.ItemChanged, index));
        }

        // Implements IBindingList.
        bool IBindingList.AllowEdit
        {
            get { return true; }
        }

        bool IBindingList.AllowNew
        {
            get { return true; }
        }

        bool IBindingList.AllowRemove
        {
            get { return true; }
        }

        bool IBindingList.SupportsChangeNotification
        {
            get { return true; }
        }

        bool IBindingList.SupportsSearching
        {
            get { return false; }
        }

        bool IBindingList.SupportsSorting
        {
            get { return true; }
        }

        // Events.
        public event ListChangedEventHandler ListChanged
        {
            add
            {
                onListChanged += value;
            }
            remove
            {
                onListChanged -= value;
            }
        }

        // Methods.
        object IBindingList.AddNew()
        {
            AllTagsItem c = new AllTagsItem();
            List.Add(c);
            return c;
        }

        void IBindingListView.RemoveFilter()
        {
            filterText = string.Empty;
            filterByCount = false;
            filterMissingOnly = false;
            filterMissingProvider = null;
            UpdateFilter();
        }

        //private int GetNextId()
        //{
        //    if (List.Count == 0)
        //        return 0;
        //    int index = 0;
        //    for (int i = 0; i < this.Count; i++)
        //    {
        //        if (((EditableTag)List[i]).Id > index)
        //            index = ((EditableTag)List[i]).Id;
        //    }
        //    return index + 1;
        //}

        // Unsupported properties.
        bool IBindingList.IsSorted
        {
            get { return _isSorted; }
        }

        ListSortDirection IBindingList.SortDirection
        {
            get { return _sortDirection; }
        }

        PropertyDescriptor IBindingList.SortProperty
        {
            get { return _propertyDescriptor; }
        }

        public string Filter
        {
            get
            {
                return filterText;
            }
            set
            {
                filterText = value;
                UpdateFilter();
            }
        }

        public ListSortDescriptionCollection SortDescriptions
        {
            get { return sortDescriptions; }
        }

        public bool SupportsAdvancedSorting
        {
            get { return false; }
        }

        public bool SupportsFiltering
        {
            get { return true; }
        }

        // Unsupported Methods.
        void IBindingList.AddIndex(PropertyDescriptor property)
        {
            throw new NotSupportedException();
        }

        void IBindingList.ApplySort(PropertyDescriptor property, ListSortDirection direction)
        {
            _propertyDescriptor = property;
            _sortDirection = direction;
            _isSorted = true;
            if (property.Name == "Tag")
            {
                if (direction == ListSortDirection.Ascending)
                {
                    this.InnerList.Sort(new SortByTagNameAscending());
                    this.tagsList.Sort(new SortByTagNameTIAscending());
                }
                else
                {
                    this.InnerList.Sort(new SortByTagNameDescending());
                    this.tagsList.Sort(new SortByTagNameTIDescending());
                }
            }
            else if (property.Name == "Count")
            {
                if (direction == ListSortDirection.Ascending)
                {
                    this.InnerList.Sort(new SortByCountAscending());
                    this.tagsList.Sort(new SortByCountTIAscending());
                }
                else
                {
                    this.InnerList.Sort(new SortByCountDescending());
                    this.tagsList.Sort(new SortByCountTIDescending());
                }
            }
            else
                { throw new NotSupportedException(); }
            OnListChanged(resetEvent);
        }

        private sealed class BatchUpdateScope : IDisposable
        {
            private AllTagsList owner;

            public BatchUpdateScope(AllTagsList owner)
            {
                this.owner = owner;
            }

            public void Dispose()
            {
                var current = owner;
                owner = null;
                current?.EndBatchUpdate();
            }
        }

        int IBindingList.Find(PropertyDescriptor property, object key)
        {
            throw new NotSupportedException();
        }

        void IBindingList.RemoveIndex(PropertyDescriptor property)
        {
            throw new NotSupportedException();
        }

        void IBindingList.RemoveSort()
        {
            throw new NotSupportedException();
        }

        public void ApplySort(ListSortDescriptionCollection sorts)
        {
            throw new NotImplementedException();
        }

        //public void RemoveFilter()
        //{
        //    throw new NotImplementedException();
        //}

        //public object Clone()
        //{
        //    EditableTagList eTagList = new EditableTagList();
        //    foreach (AllTagsItem item in List)
        //    {
        //        eTagList.Add((AllTagsItem)item.Clone(), false);
        //    }
        //    return eTagList;
        //}

        private class SortByTagNameAscending : IComparer
        {
            int IComparer.Compare(object x, object y)
            {
                AllTagsItem t1 = (AllTagsItem)x;
                AllTagsItem t2 = (AllTagsItem)y;
                return t1.Tag.CompareTo(t2.Tag);
            }
        }

        private class SortByTagNameDescending : IComparer
        {
            int IComparer.Compare(object x, object y)
            {
                AllTagsItem t1 = (AllTagsItem)x;
                AllTagsItem t2 = (AllTagsItem)y;
                return t2.Tag.CompareTo(t1.Tag);
            }
        }

        private class SortByTagNameTIAscending : IComparer<AllTagsItem>
        {
            int IComparer<AllTagsItem>.Compare(AllTagsItem x, AllTagsItem y)
            {
                return x.Tag.CompareTo(y.Tag);
            }
        }

        private class SortByTagNameTIDescending : IComparer<AllTagsItem>
        {
            int IComparer<AllTagsItem>.Compare(AllTagsItem x, AllTagsItem y)
            {
                return y.Tag.CompareTo(x.Tag);
            }
        }

        private class SortByCountAscending : IComparer
        {
            int IComparer.Compare(object x, object y)
            {
                AllTagsItem t1 = (AllTagsItem)x;
                AllTagsItem t2 = (AllTagsItem)y;
                var result = t1.Count.CompareTo(t2.Count);
                if(result == 0)
                    return t1.Tag.CompareTo(t2.Tag);
                return result;
            }
        }

        private class SortByCountDescending : IComparer
        {
            int IComparer.Compare(object x, object y)
            {
                AllTagsItem t1 = (AllTagsItem)x;
                AllTagsItem t2 = (AllTagsItem)y;
                var result = t2.Count.CompareTo(t1.Count);
                if (result == 0)
                    return t1.Tag.CompareTo(t2.Tag);
                return result;
            }
        }

        private class SortByCountTIAscending : IComparer<AllTagsItem>
        {
            int IComparer<AllTagsItem>.Compare(AllTagsItem x, AllTagsItem y)
            {
                var result = x.Count.CompareTo(y.Count);
                if (result == 0)
                    return x.Tag.CompareTo(y.Tag);
                return result;
            }
        }

        private class SortByCountTIDescending : IComparer<AllTagsItem>
        {
            int IComparer<AllTagsItem>.Compare(AllTagsItem x, AllTagsItem y)
            {
                var result = y.Count.CompareTo(x.Count);
                if (result == 0)
                    return x.Tag.CompareTo(y.Tag);
                return result;
            }
        }
    }
}
