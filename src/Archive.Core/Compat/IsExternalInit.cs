// netstandard2.0 polyfill：使 C# 9 的 init-only 属性与 record 可用。
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
