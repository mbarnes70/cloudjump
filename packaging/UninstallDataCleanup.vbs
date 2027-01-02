' D1 (t_d7ddaa4b): deferred per-user cleanup, gated on REMOVEUSERDATA.
' CustomActionData (set by the SetProperty in Product.wxs) contains the two
' user-data directories, "|" separated:
'   %APPDATA%\CloudJump|[LocalAppDataFolder]CloudJump
' Deletes each recursively if present; all errors suppressed (Return="ignore")
' so uninstall always completes even if a file is locked.
Dim fso, paths, p
Set fso = CreateObject("Scripting.FileSystemObject")
paths = Split(Session.Property("CustomActionData"), "|")
On Error Resume Next
For Each p In paths
  If Len(p) > 0 Then
    If fso.FolderExists(p) Then
      fso.DeleteFolder p, True
    End If
  End If
Next
On Error GoTo 0
