using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>入库时遇到的同名作品。两份都保留，由用户决定怎么处理。</summary>
/// <param name="Path">库里那一份登记的位置。没有来源的旧记录为空。</param>
public sealed record LibraryConflict(int MediaId, string Title, string? Path)
{
    /// <summary>
    /// 只有原文件还在时才能断定是另一份同名作品，请用户改名。原位置读不到时照着改名，存储恢复后会多出一份重复的作品。
    /// </summary>
    public string Describe(SourceLocation location) => location switch
    {
        _ when Path == null =>
            $"库里已有同名作品“{Title}”，它没有登记文件位置。认错了作品时请换一个候选；" +
            "两份都要保留时，请改一下入库标题，例如加上版本或年份。",
        SourceLocation.Present =>
            $"库里已有同名作品“{Title}”，它的文件还在原位置，这是另一份。认错了作品时请换一个候选；" +
            "两份都要保留时，请改一下入库标题，例如加上版本或年份。",
        SourceLocation.Missing =>
            $"库里已有同名作品“{Title}”，原位置已经找不到它的文件，但不能确认新位置就是原来那一份。已保留原关联和候选。" +
            "请先看看原来的存储有没有接上；确定是另一份时，再改入库标题。",
        _ => $"库里已有同名作品“{Title}”，它的原位置暂不可访问，已保留原关联和候选。请恢复连接后重新检查，先不要改标题，否则会存成重复的作品。"
    };

    /// <summary>要入库的就是它登记的那个文件，但原位置读不到，还不能确认是不是移动过来的。标题可能不同。</summary>
    internal string DescribeSameFile(string title) => title == Title ? Describe(SourceLocation.Unavailable) :
        $"库里的“{Title}”登记的就是这个文件，但原位置暂不可访问，还不能确认是不是移动过来的。已保留原关联和候选。" +
        "请恢复连接后重试。确定要另存一份时，改一下入库标题再确认。";
}
