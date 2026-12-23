namespace NineKgTools.Core.Models;

/// <summary>
/// 保存时只写用户改过的内容。页面打开之后，入库和另一个窗口可能补充、合并过这条记录，那些内容要留着。
/// </summary>
/// <remarks>三个值依次是库里现在的、页面打开时的、用户提交的。</remarks>
internal static class Edited
{
    public static T Value<T>(T current, T shown, T edited) => EqualityComparer<T>.Default.Equals(shown, edited) ? current : edited;

    /// <summary>没有内容和只差首尾空白都不算改过。</summary>
    public static string? Text(string? current, string? shown, string? edited) =>
        (shown ?? "").Trim() == (edited ?? "").Trim() ? current : edited;

    /// <summary>按加入和去掉的合并。在别处没有改过时，连同顺序都以用户提交的为准。</summary>
    public static List<T> Items<T>(List<T> current, List<T> shown, List<T> edited) =>
        current.SequenceEqual(shown) ? [.. edited.Distinct()] : [.. current.Except(shown.Except(edited)).Union(edited.Except(shown))];
}
