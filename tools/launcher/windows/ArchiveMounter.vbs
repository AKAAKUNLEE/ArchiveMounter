' ArchiveMounter 便携版无窗口启动器
' 入参与 ArchiveMounter.cmd 一致，转发给 app\ArchiveMounter.exe
Option Explicit

Dim fso, shell, root, exe, dataDir, i, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")

root = fso.GetParentFolderName(WScript.ScriptFullName)
exe = fso.BuildPath(fso.BuildPath(root, "app"), "ArchiveMounter.exe")

If Not fso.FileExists(exe) Then
  MsgBox "未找到 app\ArchiveMounter.exe，包可能不完整。", 16, "ArchiveMounter"
  WScript.Quit 1
End If

' 数据落在包内 data\，实现绿色便携
dataDir = fso.BuildPath(root, "data")
shell.Environment("PROCESS")("AM_DATA_DIR") = dataDir

cmd = """" & exe & """"
For i = 0 To WScript.Arguments.Count - 1
  cmd = cmd & " """ & WScript.Arguments(i) & """"
Next

shell.CurrentDirectory = root
shell.Run cmd, 0, False
