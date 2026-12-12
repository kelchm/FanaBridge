// net48 polyfill for the type the C# 9 compiler needs for init accessors and records (compiler-only; type missing on TFM).
// Exception to directory/namespace literalness: System.Runtime.CompilerServices by definition.
#pragma warning disable IDE0130 // Polyfill type must live in System.Runtime.CompilerServices by definition
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
