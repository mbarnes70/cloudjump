using System;
using System.IO;
using System.Runtime.InteropServices;
using WixToolset.Dtf.WindowsInstaller;

namespace CloudJump.UninstallCA
{
    public class CustomActions
    {
        // P/Invoke for native MessageBoxW — avoids Windows Forms dependency.
        private const int MB_YESNO = 0x00000004;
        private const int MB_ICONQUESTION = 0x00000020;
        private const int MB_DEFBUTTON2 = 0x00000100;
        private const int IDYES = 6;
        private const int IDNO = 7;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, int uType);

        // D1 (t_d7ddaa4b): interactive-uninstall prompt "Delete CloudJump settings & data?".
        // Scheduled in the InstallUISequence after InstallValidate, REMOVE="ALL" only,
        // so silent uninstalls (msiexec /x /qn) never see it and data is preserved.
        // YES -> sets REMOVEUSERDATA=1, which gates the deferred RemoveUserData action.
        [CustomAction]
        public static ActionResult UninstallDataPrompt(Session session)
        {
            session.Log("Begin UninstallDataPrompt");
            try
            {
                // Only show prompt in interactive UI sequence (already gated by sequence condition).
                // Use native MessageBoxW for a clean modal dialog with no extra dependencies.
                string message = "Do you also want to delete CloudJump settings and data?\n\n" +
                                 "YES removes settings, voice models and run history (%APPDATA%\\CloudJump and %LOCALAPPDATA%\\CloudJump) " +
                                 "so the next install starts fresh with the onboarding tour. NO keeps your data.";
                string caption = "Uninstall CloudJump";

                int result = MessageBoxW(IntPtr.Zero, message, caption,
                    MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2);

                if (result == IDYES)
                {
                    session["REMOVEUSERDATA"] = "1";
                    session.Log("User chose YES -> REMOVEUSERDATA=1");
                }
                else
                {
                    session.Log("User chose NO -> REMOVEUSERDATA not set (data preserved)");
                }
            }
            catch (Exception ex)
            {
                session.Log($"UninstallDataPrompt error (non-fatal): {ex.Message}");
                // On any error, default to preserving data (safe default)
            }
            return ActionResult.Success;
        }

        // D1 (t_d7ddaa4b): deferred per-user cleanup, gated on REMOVEUSERDATA.
        // CustomActionData (set by the SetProperty in Product.wxs) contains the two
        // user-data directories, "|" separated:
        //   %APPDATA%\CloudJump|[LocalAppDataFolder]CloudJump
        // Deletes each recursively if present; all errors suppressed so uninstall
        // always completes even if a file is locked.
        [CustomAction]
        public static ActionResult RemoveUserData(Session session)
        {
            session.Log("Begin RemoveUserData");
            try
            {
                string cad = session["CustomActionData"];
                if (string.IsNullOrEmpty(cad))
                {
                    session.Log("No CustomActionData provided; nothing to clean up.");
                    return ActionResult.Success;
                }

                string[] paths = cad.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string p in paths)
                {
                    string expanded = session.Format(p);
                    if (string.IsNullOrEmpty(expanded))
                        continue;

                    session.Log($"Attempting to delete: {expanded}");
                    try
                    {
                        if (Directory.Exists(expanded))
                        {
                            Directory.Delete(expanded, recursive: true);
                            session.Log($"Deleted: {expanded}");
                        }
                        else
                        {
                            session.Log($"Directory does not exist (already clean): {expanded}");
                        }
                    }
                    catch (Exception ex)
                    {
                        // Ignore ALL errors — uninstall must complete.
                        session.Log($"Delete failed (ignored): {expanded} — {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                session.Log($"RemoveUserData unexpected error (non-fatal): {ex.Message}");
            }
            return ActionResult.Success;
        }
    }
}