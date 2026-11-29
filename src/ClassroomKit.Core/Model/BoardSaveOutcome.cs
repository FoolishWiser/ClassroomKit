namespace ClassroomKit.Core.Model;

/// <summary>
/// 一次板书保存的完整结果：除了成败，还告诉调用方文件是否真的落盘、清屏是否完成、归档是否成功，
/// 避免「保存失败却提示已保存」或「清屏失败仍然报成功」。
/// </summary>
public sealed record BoardSaveOutcome(
    bool Ok,
    string Message,
    bool Saved,
    bool Cleared,
    string ClearMessage,
    bool ArchiveOk)
{
    public static BoardSaveOutcome Fail(string message)
        => new(false, message, false, false, "", false);

    public static BoardSaveOutcome FromLegacy((bool Ok, string Message) result)
        => new(result.Ok, result.Message, result.Ok, false, "", result.Ok);
}
