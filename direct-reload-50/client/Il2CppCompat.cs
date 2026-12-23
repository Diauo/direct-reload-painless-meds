using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using SPTushonka.Reflection.Il2Cpp;

namespace RZDirectReload.Client;

/// <summary>
/// IL2CPP 互操作安全工具：
/// IL2CPP interop 会为同一个原生对象反复创建新的托管包装，并且包装的 C# 静态类型以返回签名为准。
/// 因此对游戏对象始终按 Pointer 比较身份、按 TryCast&lt;T&gt;() 做向下转型，绝不依赖 ReferenceEquals / is / as。
/// </summary>
internal static class Il2CppCompat
{
    internal static bool Same(IIl2CppObjectBase? a, IIl2CppObjectBase? b)
    {
        bool aNull = a == null || a.Pointer == IntPtr.Zero;
        bool bNull = b == null || b.Pointer == IntPtr.Zero;
        if (aNull || bNull)
        {
            return aNull == bNull;
        }

        return a!.Pointer == b!.Pointer;
    }

    internal static T? TryCast<T>(IIl2CppObjectBase? obj) where T : class
        => obj == null || obj.Pointer == IntPtr.Zero ? null : obj.TryCast<T>();

    internal static IReadOnlyList<T> Enumerate<T>(Il2CppSystem.Collections.Generic.IEnumerable<T>? source)
        => source == null ? Array.Empty<T>() : Il2CppConversions.ToManagedList(source);

    internal static string TypeName(IIl2CppObjectBase? obj, bool fullName = false)
    {
        if (obj == null || obj.Pointer == IntPtr.Zero)
        {
            return "null";
        }

        try
        {
            var il2cppObj = obj.TryCast<Il2CppSystem.Object>();
            var type = il2cppObj?.GetIl2CppType();
            if (type != null)
            {
                return (fullName ? type.FullName : type.Name) ?? obj.GetType().Name;
            }
        }
        catch
        {
            // fall through
        }

        return fullName ? (obj.GetType().FullName ?? obj.GetType().Name) : obj.GetType().Name;
    }
}
