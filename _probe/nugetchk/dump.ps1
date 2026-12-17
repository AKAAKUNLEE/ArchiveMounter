$ErrorActionPreference = 'Stop'
$dll = "D:\Portable Application\ArchiveMounter\_probe\nugetchk\pkg\lib\net8.0\DokanNet.dll"
$asm = [System.Reflection.Assembly]::LoadFrom($dll)
$names = @('DokanNet.Dokan','DokanNet.DokanInstance','DokanNet.DokanInstanceBuilder','DokanNet.Native.DOKAN_OPTIONS','DokanNet.Native.DOKAN_OPTIONS+NATIVE_STRUCT')
foreach ($n in $names) {
    $t = $asm.GetType($n)
    if ($null -eq $t) { Write-Output "== $n NOT FOUND"; continue }
    Write-Output "== $($t.FullName)"
    if ($t.IsEnum) {
        [Enum]::GetNames($t) | ForEach-Object { Write-Output "  enum $_" }
        continue
    }
    $t.GetConstructors() | ForEach-Object { Write-Output "  ctor($((($_.GetParameters() | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', ')))" }
    $t.GetMethods([System.Reflection.BindingFlags]'Public,Instance,Static,DeclaredOnly') | ForEach-Object {
        Write-Output ("  {0}{1} {2}({3})" -f ($(if($_.IsStatic){'static '}else{''})), $_.ReturnType.Name, $_.Name, (($_.GetParameters() | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', '))
    }
    $t.GetProperties([System.Reflection.BindingFlags]'Public,Instance,Static,DeclaredOnly') | ForEach-Object {
        Write-Output ("  prop {0} {1}" -f $_.PropertyType.Name, $_.Name)
    }
    $t.GetFields([System.Reflection.BindingFlags]'Public,Instance,Static,DeclaredOnly') | ForEach-Object {
        Write-Output ("  field {0} {1}" -f $_.FieldType.Name, $_.Name)
    }
}
