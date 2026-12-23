using System;
using System.IO;
using System.Security;
using System.Security.Cryptography;

// File paths can contain account names, error text can contain input. Only
// show fixed explanations and the numeric Windows error to the person saving.
internal static class ModelSaveIssue
{
    internal static string Code(Exception error) => "（0x" + error.HResult.ToString("X8") + "）";
    internal static string Describe(Exception error)
    {
        if (error is InvalidDataException)
            return "设置中有无效或过长的项目。请检查模型列表和任务库。" + Code(error);
        if (error is InvalidOperationException && error.Message == "本地设置或任务库已被其他实例更新。请重新打开应用后再保存。")
            return "其他窗口已更新设置。请重新打开应用后再保存。";
        if (error is IOException && error.Message == "设置目录与已有文件冲突。")
            return "本机设置目录与已有文件冲突。" + Code(error);
        int number = error.HResult & 0xffff;
        string detail;
        if (error is CryptographicException)
            detail = "Windows 无法用当前账户加密设置。请重新登录 Windows 后再试。";
        else if (error is UnauthorizedAccessException || error is SecurityException || number == 5)
            detail = "Windows 拒绝写入本机设置，请检查当前账户的写入权限。";
        else if (error is PathTooLongException || error is DirectoryNotFoundException || number == 3)
            detail = "找不到可用的本机设置路径。";
        else if (number == 32 || number == 33 || (error.InnerException is IOException cause &&
            ((cause.HResult & 0xffff) == 32 || (cause.HResult & 0xffff) == 33)))
        {
            detail = "设置文件正被占用。请关闭其他实例后重试。";
            error = error.InnerException as IOException ?? error;
        }
        else if (number == 112 || number == 39 || number == 1295)
            detail = "磁盘空间或当前账户的可用配额不足。";
        else if (number == 183 || number == 80)
            detail = "本机设置路径与已有文件冲突。";
        else if (number == 1175)
            detail = "Windows 无法替换设置文件。请检查文件是否被占用或设为只读。";
        else if (error is IOException)
            detail = "Windows 未能写入本机设置。";
        else
            detail = "未能加密保存设置。";
        return detail + Code(error);
    }
}
