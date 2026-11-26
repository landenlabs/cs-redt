using System;
using System.Collections;
using System.Windows.Forms;

namespace nsREDT
{
    /// <summary>
    /// Two-tier ListView column sorter.
    /// Sub-items whose Tag holds an IComparable (e.g. DateTime) compare by Tag,
    /// otherwise by text (ordinal, case-insensitive).
    ///
    /// Author: Dennis Lang - 2009, https://landenlabs.com/
    /// </summary>
    public class ListViewColumnSorter : IComparer
    {
        public int SortColumn1, SortColumn2;
        public SortOrder Order1 = SortOrder.None, Order2 = SortOrder.None;

        /// <summary>Click on a column: toggle its order, or make it primary and demote the old primary.</summary>
        public void SelectColumn(int column)
        {
            if (column == SortColumn1)
            {
                Order1 = Order1 == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
                return;
            }
            SortColumn2 = SortColumn1;
            Order2 = Order1;
            SortColumn1 = column;
            Order1 = SortOrder.Ascending;
        }

        public int Compare(object x, object y)
        {
            ListViewItem a = (ListViewItem)x, b = (ListViewItem)y;
            int result = Compare(SortColumn1, Order1, a, b);
            if (result == 0 && SortColumn2 != SortColumn1)
                result = Compare(SortColumn2, Order2, a, b);
            return result;
        }

        private static int Compare(int column, SortOrder order, ListViewItem a, ListViewItem b)
        {
            if (order == SortOrder.None)
                return 0;
            if (column >= a.SubItems.Count || column >= b.SubItems.Count)
                return a.SubItems.Count - b.SubItems.Count;

            ListViewItem.ListViewSubItem sa = a.SubItems[column], sb = b.SubItems[column];
            IComparable ta = sa.Tag as IComparable;
            int result = (ta != null && sb.Tag != null && sa.Tag.GetType() == sb.Tag.GetType())
                ? ta.CompareTo(sb.Tag)
                : string.Compare(sa.Text, sb.Text, StringComparison.OrdinalIgnoreCase);

            return order == SortOrder.Descending ? -result : result;
        }
    }
}
