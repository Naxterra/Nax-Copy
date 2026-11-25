using System.Globalization;
using NaxCopy.Core;
using L = NaxCopy.LocalizationService;

namespace NaxCopy;

/// <summary>
/// A failure as the user reads it: the app's own sentence in the UI language, with Windows' error text (which Windows
/// gives in its own language) where one belongs. The engine's English message stays for the CLI and logs.
/// </summary>
public static class FailureText
{
    public static string Of(ItemFailure failure)
    {
        var detail = failure.Detail ?? failure.Message;
        return failure.Kind switch
        {
            FailureKind.SourceNotDeleted => L.Format("FailSourceNotDeleted", detail),
            FailureKind.VerifyMismatch => L.Get("FailVerifyMismatch"),
            FailureKind.VerifyError => L.Format("FailVerifyError", detail),
            FailureKind.LinkNotMoved => L.Format("FailLinkNotMoved", failure.Detail ?? ""),
            FailureKind.IntoItself => L.Get("FailIntoItself"),
            FailureKind.SourceGone => L.Get("FailSourceGone"),
            FailureKind.FolderReplacesFile => L.Get("FailFolderReplacesFile"),
            FailureKind.FileReplacesFolder => L.Get("FailFileReplacesFolder"),
            FailureKind.FolderLeftByExplorer when long.TryParse(failure.Detail, NumberStyles.Integer, CultureInfo.InvariantCulture, out var left)
                => L.Format("FailFolderLeft", left.ToString("N0", CultureInfo.CurrentCulture)),
            FailureKind.BinRecordLeft => L.Format("FailBinRecord", detail),
            FailureKind.DriveRoot => L.Get("FailDriveRoot"),
            FailureKind.SameFile => L.Get("FailSameFile"),
            FailureKind.FolderChanged => L.Get("FailFolderChanged"),
            FailureKind.PartialAfterLostDrive => L.Get("FailPartialAfterLostDrive"),
            FailureKind.LinkSkipped => L.Format("FailLinkSkipped", failure.Detail ?? ""),
            FailureKind.NotFullPath => L.Get("FailNotFullPath"),
            FailureKind.SourceFolderLeft when failure.ErrorCode == 0 => L.Get("FailSourceFolderLeft"),
            FailureKind.SourceFolderLeft => L.Format("FailSourceFolderNotRemoved", detail),
            FailureKind.NoSpace when failure.Detail?.Split('|') is [var needed, var free]
                && long.TryParse(needed, CultureInfo.InvariantCulture, out var neededBytes) && long.TryParse(free, CultureInfo.InvariantCulture, out var freeBytes)
                => L.Format("FailNoSpace", ByteFormat.Format(neededBytes), ByteFormat.Format(freeBytes)),
            _ => detail,
        };
    }
}