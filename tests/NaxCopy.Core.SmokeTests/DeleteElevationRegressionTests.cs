using System.Security.AccessControl;
using System.Security.Principal;
using NaxCopy.Core;

internal static class DeleteElevationRegressionTests
{
    public static async Task RunAsync(string root, string? otherRoot, Action<bool, string> check)
    {
        var testRoot = Path.Combine(root, "delete-permissions");
        var selected = Path.Combine(testRoot, "selected");
        var nested = Path.Combine(selected, "inner");
        var protectedFile = Path.Combine(nested, "protected.swidtag");
        var attrDeniedFolder = Path.Combine(testRoot, "attr-denied-folder");
        var attrDeniedChild = Path.Combine(attrDeniedFolder, "no-read-attr-child.txt");
        var attrDeniedTop = Path.Combine(testRoot, "no-read-attr-top.txt");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(attrDeniedFolder);
        File.WriteAllText(protectedFile, "test content");
        var identity = WindowsIdentity.GetCurrent().User!;
        var directoryAcl = new DirectoryInfo(nested).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var originalFileAcl = new FileInfo(protectedFile).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var selectedAcl = new DirectoryInfo(selected).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        static void RestoreDirectory(string path, string sddl)
        {
            var acl = new DirectorySecurity();
            acl.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            new DirectoryInfo(path).SetAccessControl(acl);
        }
        static void RestoreFile(string path, string sddl)
        {
            var acl = new FileSecurity();
            acl.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
            new FileInfo(path).SetAccessControl(acl);
        }
        var link = Path.Combine(testRoot, "link");
        try
        {
            var childAcl = new DirectoryInfo(nested).GetAccessControl();
            childAcl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny));
            new DirectoryInfo(nested).SetAccessControl(childAcl);
            var fileAcl = new FileInfo(protectedFile).GetAccessControl();
            fileAcl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.Delete, AccessControlType.Deny));
            new FileInfo(protectedFile).SetAccessControl(fileAcl);

            check(FolderAccess.CanDelete(nested) && !FolderAccess.CanDelete(protectedFile),
                "delete permissions: a selected folder can be deleted while a protected child cannot");
            check(FolderAccess.NeedsElevation(new CopyRequest([nested], "", CopyMode.Delete)),
                "delete permissions: a protected file inside a deletable folder requires elevation before deleting");
            check(FolderAccess.NeedsElevation(new CopyRequest([selected], "", CopyMode.Delete)),
                "delete permissions: a protected file deeper in a selection requires elevation too");
            var sameVolTarget = Path.Combine(testRoot, "same-vol-move-dst");
            Directory.CreateDirectory(sameVolTarget);
            check(!FolderAccess.NeedsElevation(new CopyRequest([selected], sameVolTarget, CopyMode.Move)),
                "move permissions: a plain same-volume folder rename needs no elevation when the folder itself is deletable");
            var mergeTarget = Path.Combine(testRoot, "merge-move-dst");
            Directory.CreateDirectory(Path.Combine(mergeTarget, "selected"));
            check(FolderAccess.NeedsElevation(new CopyRequest([selected], mergeTarget, CopyMode.Move)),
                "move permissions: a folder-merging move checks inner files and requests elevation when a child cannot be deleted");
            if (otherRoot is not null)
            {
                check(FolderAccess.NeedsElevation(new CopyRequest([selected], Path.Combine(otherRoot, "cross-move-dst"), CopyMode.Move)),
                    "move permissions: a cross-drive move checks inner files and requests elevation when a child cannot be deleted");
            }
            var result = await new CopyJob(new CopyRequest([nested], "", CopyMode.Delete)).RunAsync();
            check(result.Failures is [{ Source: var failedSource, ErrorCode: 5 }] && failedSource == protectedFile
                  && File.Exists(protectedFile) && Directory.Exists(nested),
                "delete permissions: the unelevated engine reproduces access denied and leaves protected content intact");

            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, nested })
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new IOException("Could not create the junction fixture.");
            check(!FolderAccess.NeedsElevation(new CopyRequest([link], "", CopyMode.Delete)),
                "delete permissions: a selected junction does not inspect its protected target");
            var linkContainer = Path.Combine(testRoot, "link-container");
            Directory.CreateDirectory(linkContainer);
            var nestedLink = Path.Combine(linkContainer, "link");
            Directory.Move(link, nestedLink);
            link = nestedLink;
            check(!FolderAccess.NeedsElevation(new CopyRequest([linkContainer], "", CopyMode.Delete)),
                "delete permissions: a junction inside a selection does not require rights on its target");

            var unreadableAcl = new DirectoryInfo(selected).GetAccessControl();
            unreadableAcl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.ListDirectory, AccessControlType.Deny));
            new DirectoryInfo(selected).SetAccessControl(unreadableAcl);
            check(FolderAccess.NeedsElevation(new CopyRequest([selected], "", CopyMode.Delete)),
                "delete permissions: an unreadable selected folder requires elevation rather than skipping its contents");
            RestoreDirectory(selected, selectedAcl);

            check(!FolderAccess.NeedsElevation(new CopyRequest([], "", CopyMode.Delete) { RemoveIfEmpty = [selected] }),
                "delete permissions: remove-if-empty parents do not inspect unselected contents");
            RestoreDirectory(nested, directoryAcl);
            check(!FolderAccess.NeedsElevation(new CopyRequest([nested], "", CopyMode.Delete)),
                "delete permissions: a folder's delete-child right avoids unnecessary elevation for its immediate files");
            childAcl = new DirectoryInfo(nested).GetAccessControl();
            childAcl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny));
            new DirectoryInfo(nested).SetAccessControl(childAcl);
            RestoreFile(protectedFile, originalFileAcl);
            check(!FolderAccess.NeedsElevation(new CopyRequest([nested], "", CopyMode.Delete)),
                "delete permissions: a folder without delete-child rights needs no elevation when each child permits deletion");
            using (File.Open(protectedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                check(!FolderAccess.NeedsElevation(new CopyRequest([nested], "", CopyMode.Delete)),
                    "delete permissions: a child's sharing violation does not request administrator rights");
            check(File.ReadAllText(protectedFile) == "test content",
                "delete permissions: permission checks do not modify the selected files");

            // A file inside a writable folder whose own DACL denies ReadAttributes and Synchronize still deletes via
            // the parent's FILE_DELETE_CHILD without elevation (both DeleteInFolder and DeleteOnce).
            File.WriteAllText(attrDeniedChild, "child");
            File.WriteAllText(attrDeniedTop, "top");
            var childDenyAttr = new FileInfo(attrDeniedChild).GetAccessControl();
            childDenyAttr.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.ReadAttributes | FileSystemRights.Synchronize, AccessControlType.Deny));
            new FileInfo(attrDeniedChild).SetAccessControl(childDenyAttr);
            var topDenyAttr = new FileInfo(attrDeniedTop).GetAccessControl();
            topDenyAttr.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.ReadAttributes | FileSystemRights.Synchronize, AccessControlType.Deny));
            new FileInfo(attrDeniedTop).SetAccessControl(topDenyAttr);
            check(!FolderAccess.NeedsElevation(new CopyRequest([attrDeniedFolder], "", CopyMode.Delete))
                  && !FolderAccess.NeedsElevation(new CopyRequest([attrDeniedTop], "", CopyMode.Delete)),
                "delete permissions: denying ReadAttributes and Synchronize inside a writable folder needs no elevation");
            var deleteDeniedResult = await new CopyJob(new CopyRequest([attrDeniedFolder, attrDeniedTop], "", CopyMode.Delete)).RunAsync();
            check(deleteDeniedResult.Failures.Count == 0 && !Directory.Exists(attrDeniedFolder) && !File.Exists(attrDeniedTop),
                $"delete permissions: FILE_DELETE_CHILD deletes files lacking ReadAttributes and Synchronize without elevation ({deleteDeniedResult.Failures.FirstOrDefault()?.Message})");
        }
        finally
        {
            RestoreDirectory(selected, selectedAcl);
            RestoreDirectory(nested, directoryAcl);
            RestoreFile(protectedFile, originalFileAcl);
            if (File.Exists(attrDeniedChild))
            {
                var a = new FileInfo(attrDeniedChild).GetAccessControl();
                a.PurgeAccessRules(identity);
                new FileInfo(attrDeniedChild).SetAccessControl(a);
            }
            if (File.Exists(attrDeniedTop))
            {
                var a = new FileInfo(attrDeniedTop).GetAccessControl();
                a.PurgeAccessRules(identity);
                new FileInfo(attrDeniedTop).SetAccessControl(a);
            }
            if (Directory.Exists(link))
                Directory.Delete(link); // the junction only, never its target
        }
    }
}
