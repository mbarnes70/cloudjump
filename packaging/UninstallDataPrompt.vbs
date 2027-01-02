' D1 (t_d7ddaa4b): interactive-uninstall prompt "Delete CloudJump settings & data?".
' Scheduled in the InstallUISequence after InstallValidate, REMOVE="ALL" only,
' so silent uninstalls (msiexec /x /qn) never see it and data is preserved.
' YES -> sets REMOVEUSERDATA=1, which gates the deferred RemoveUserData action.
Dim answer
answer = MsgBox("Do you also want to delete CloudJump settings and data?" & vbCrLf & vbCrLf & _
  "YES removes settings, voice models and run history (%APPDATA%\CloudJump and %LOCALAPPDATA%\CloudJump) so the next install starts fresh with the onboarding tour. NO keeps your data.", _
  vbYesNo + vbQuestion, "Uninstall CloudJump")
If answer = vbYes Then
  Session.Property("REMOVEUSERDATA") = "1"
End If
