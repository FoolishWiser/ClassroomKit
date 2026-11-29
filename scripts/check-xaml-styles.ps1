# 检查 XAML 里 Style="{StaticResource X}" 的元素类型与样式 TargetType 是否一致。
# WPF 不校验这个：把 TextBox 的样式套到 ComboBox 上能编译通过，运行时 InitializeComponent 才抛
# XamlParseException，整个主界面和托盘一起消失（1.1.0 的 LabPage 就是这样崩的）。
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Definition)
$files = Get-ChildItem -Path (Join-Path $root "src") -Recurse -Filter *.xaml -File
$styles = @{}
$errors = @()

foreach ($file in $files) {
    $text = Get-Content $file.FullName -Raw
    foreach ($m in [regex]::Matches($text, '<Style\b[^>]*>')) {
        $tag = $m.Value
        $key = [regex]::Match($tag, 'x:Key="([^"]+)"')
        $target = [regex]::Match($tag, 'TargetType="([^"]+)"')
        if (-not $key.Success -or -not $target.Success) { continue }
        $type = $target.Groups[1].Value -replace '^\{x:Type\s*', '' -replace '\}$', ''
        $styles[$key.Groups[1].Value] = $type.Trim()
    }
}

foreach ($file in $files) {
    $text = Get-Content $file.FullName -Raw
    foreach ($m in [regex]::Matches($text, '<(?<tag>[A-Za-z][A-Za-z0-9.]*)\b[^>]*Style="\{StaticResource\s+(?<key>[^}]+)\}"')) {
        $tagName = $m.Groups['tag'].Value
        $keyName = $m.Groups['key'].Value.Trim()
        if (-not $styles.ContainsKey($keyName)) { continue }
        $expected = $styles[$keyName]
        if ($expected -ne $tagName) {
            $line = ($text.Substring(0, $m.Index) -split "`n").Count
            $errors += "$($file.FullName):$line  <$tagName> 用了 TargetType=$expected 的样式 $keyName"
        }
    }
}

if ($errors.Count -gt 0) {
    $errors | ForEach-Object { Write-Host "错误：$_" }
    throw "XAML 样式类型不匹配（$($errors.Count) 处）"
}
Write-Host "XAML 样式类型检查通过（$($files.Count) 个文件）"
