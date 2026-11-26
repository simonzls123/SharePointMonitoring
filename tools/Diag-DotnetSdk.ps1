$o='C:\SharePointMonitoring\tools\diag-dotnet-sdk.log'
"== dotnet --list-sdks ==" | Out-File $o -Encoding utf8
(& dotnet --list-sdks) 2>&1 | Out-File $o -Append -Encoding utf8
"== dotnet --list-runtimes ==" | Out-File $o -Append -Encoding utf8
(& dotnet --list-runtimes) 2>&1 | Out-File $o -Append -Encoding utf8
"done" | Out-File $o -Append -Encoding utf8
