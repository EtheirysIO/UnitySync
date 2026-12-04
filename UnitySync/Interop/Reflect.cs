using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace UnitySync.Interop;

/// <summary>
/// Late-bound access to another plugin's objects. The sync clients live in their own AssemblyLoadContexts, so we never
/// compile against their types: members are found by name at runtime (public or not, walking base types) and cached
/// per type. Missing members return null instead of throwing, so a client update degrades one feature, not the plugin.
/// </summary>
internal static class Reflect
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static readonly ConcurrentDictionary<(Type, string), MemberInfo?> Members = new();

    /// <summary>A property or field value by name, or null when the object or member is missing.</summary>
    public static object? Get(object? target, string name)
    {
        if (target == null)
            return null;
        var member = FindMember(target.GetType(), name);
        return member switch
        {
            PropertyInfo p => p.GetValue(p.GetMethod!.IsStatic ? null : target),
            FieldInfo f => f.GetValue(f.IsStatic ? null : target),
            _ => null,
        };
    }

    /// <summary>Sets a property (with a setter) or field by name. False when the member is missing or read-only.</summary>
    public static bool Set(object target, string name, object? value)
    {
        switch (FindMember(target.GetType(), name))
        {
            case PropertyInfo { SetMethod: not null } p:
                p.SetValue(target, value);
                return true;
            case FieldInfo { IsInitOnly: false, IsLiteral: false } f:
                f.SetValue(target, value);
                return true;
            default:
                return false;
        }
    }

    public static string? GetString(object? target, string name) => Get(target, name) as string;

    public static bool GetBool(object? target, string name) => Get(target, name) is true;

    public static bool Has(object? target, string name) => target != null && FindMember(target.GetType(), name) != null;

    /// <summary>The declared type of a property or field (null when missing): works when the value itself is null.</summary>
    public static Type? MemberType(object? target, string name) => target == null ? null : FindMember(target.GetType(), name) switch
    {
        PropertyInfo p => p.PropertyType,
        FieldInfo f => f.FieldType,
        _ => null,
    };

    /// <summary>
    /// Drops every cached member. Called when a client detaches, so the cache doesn't keep a reloaded client's types
    /// (and with them its unloadable load context) alive.
    /// </summary>
    public static void ForgetMembers()
    {
        Members.Clear();
        Methods.Clear();
    }

    private static MemberInfo? FindMember(Type type, string name) =>
        Members.GetOrAdd((type, name), static key =>
        {
            for (var t = key.Item1; t != null; t = t.BaseType)
            {
                // Explicit interface implementations and DeclaredOnly keep ambiguity out of the lookup.
                var prop = t.GetProperties(All | BindingFlags.DeclaredOnly).FirstOrDefault(p => p.Name == key.Item2 && p.GetIndexParameters().Length == 0);
                if (prop?.GetMethod != null)
                    return prop;
                var field = t.GetField(key.Item2, All | BindingFlags.DeclaredOnly);
                if (field != null)
                    return field;
            }
            return null;
        });

    private static readonly ConcurrentDictionary<(Type, string, string), MethodInfo?> Methods = new();

    /// <summary>
    /// Finds an instance or static method by name whose parameters accept these arguments. Remembered per type, name and
    /// argument types: searching a type's methods is slow, and some are called for every pair every second.
    /// </summary>
    public static MethodInfo? FindMethod(Type type, string name, params object?[] args)
    {
        var signature = args.Length == 0 ? string.Empty : string.Join(',', args.Select(a => a?.GetType().FullName ?? "null"));
        return Methods.GetOrAdd((type, name, signature), _ => SearchMethod(type, name, args));
    }

    private static MethodInfo? SearchMethod(Type type, string name, object?[] args)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            foreach (var m in t.GetMethods(All | BindingFlags.DeclaredOnly))
            {
                if (m.Name != name || m.IsGenericMethodDefinition)
                    continue;
                var ps = m.GetParameters();
                if (ps.Length >= args.Length && Accepts(ps, args) && ps.Skip(args.Length).All(p => p.HasDefaultValue))
                    return m;
            }
        }
        return null;
    }

    /// <summary>Calls a method by name. Optional parameters past <paramref name="args"/> take their defaults.</summary>
    public static object? Call(object target, string name, params object?[] args)
    {
        var m = FindMethod(target.GetType(), name, args)
                ?? throw new MissingMethodException(target.GetType().FullName, name);
        return m.Invoke(m.IsStatic ? null : target, Pad(m, args));
    }

    public static bool TryCall(object? target, string name, out object? result, params object?[] args)
    {
        result = null;
        if (target == null)
            return false;
        var m = FindMethod(target.GetType(), name, args);
        if (m == null)
            return false;
        result = m.Invoke(m.IsStatic ? null : target, Pad(m, args));
        return true;
    }

    /// <summary>Calls a method that returns a Task. A missing method or non-task result is an error.</summary>
    public static Task CallAsync(object target, string name, params object?[] args) =>
        Call(target, name, args) as Task ?? Task.CompletedTask;

    private static object?[] Pad(MethodInfo m, object?[] args)
    {
        var ps = m.GetParameters();
        if (ps.Length == args.Length)
            return args;
        var full = new object?[ps.Length];
        Array.Copy(args, full, args.Length);
        for (var i = args.Length; i < ps.Length; i++)
            full[i] = DefaultOf(ps[i]);
        return full;
    }

    /// <summary>
    /// Builds an instance of a type from another load context using its widest public constructor: the given
    /// arguments go first, the rest take their default values (records with optional members).
    /// </summary>
    public static object Create(Type type, params object?[] args)
    {
        var ctor = type.GetConstructors()
                       .Where(c => c.GetParameters().Length >= args.Length)
                       .OrderBy(c => c.GetParameters().Length)
                       .FirstOrDefault(c => Accepts(c.GetParameters(), args))
                   ?? throw new MissingMethodException(type.FullName, ".ctor");
        var ps = ctor.GetParameters();
        var full = new object?[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            if (i < args.Length)
                full[i] = args[i];
            else
                full[i] = DefaultOf(ps[i]);
        }
        return ctor.Invoke(full);
    }

    /// <summary>A parameter's declared default, or the type's default when it has none.</summary>
    private static object? DefaultOf(ParameterInfo p)
    {
        if (p.HasDefaultValue)
            return p.DefaultValue is DBNull ? null : p.DefaultValue;
        return p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
    }

    /// <summary>True when each argument fits its parameter (null only for reference or nullable types).</summary>
    private static bool Accepts(ParameterInfo[] ps, object?[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == null)
            {
                if (ps[i].ParameterType.IsValueType && Nullable.GetUnderlyingType(ps[i].ParameterType) == null)
                    return false;
            }
            else if (!ps[i].ParameterType.IsInstanceOfType(args[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Enumerates a collection, unwrapping dictionary entries to their values (the clients expose both lists and
    /// dictionaries of pairs and groups).
    /// </summary>
    public static IEnumerable<object> Values(object? collection)
    {
        if (collection is not IEnumerable items)
            yield break;
        foreach (var item in items)
        {
            if (item == null)
                continue;
            if (!AsEntry(item, out _, out var value))
                yield return item;
            else if (value != null)
                yield return value;
        }
    }

    /// <summary>Enumerates dictionary entries as (key, value) pairs.</summary>
    public static IEnumerable<(object Key, object? Value)> Entries(object? dictionary)
    {
        if (dictionary is not IEnumerable items)
            yield break;
        foreach (var item in items)
        {
            if (item != null && AsEntry(item, out var key, out var value))
                yield return (key, value);
        }
    }

    /// <summary>Splits a DictionaryEntry or KeyValuePair&lt;,&gt; into key and value; false for anything else.</summary>
    private static bool AsEntry(object item, out object key, out object? value)
    {
        if (item is DictionaryEntry de)
        {
            (key, value) = (de.Key, de.Value);
            return true;
        }
        var t = item.GetType();
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
        {
            key = t.GetProperty("Key")!.GetValue(item)!;
            value = t.GetProperty("Value")!.GetValue(item);
            return true;
        }
        (key, value) = (item, null);
        return false;
    }

    // ---------------------------------------------------------------- flags enums from another load context

    /// <summary>True when the flags enum value has the named flag set (false if the enum has no such flag).</summary>
    public static bool HasFlag(object? enumValue, string flag)
    {
        if (enumValue == null || !enumValue.GetType().IsEnum || !TryFlag(enumValue.GetType(), flag, out var bit))
            return false;
        return (Convert.ToInt64(enumValue) & bit) != 0;
    }

    /// <summary>Returns the enum value with the named flags set or cleared. Unknown flag names are ignored.</summary>
    public static object WithFlags(object enumValue, bool set, params string[] flags)
    {
        var type = enumValue.GetType();
        var bits = Convert.ToInt64(enumValue);
        foreach (var flag in flags)
        {
            if (!TryFlag(type, flag, out var bit))
                continue;
            bits = set ? bits | bit : bits & ~bit;
        }
        return Enum.ToObject(type, bits);
    }

    private static bool TryFlag(Type enumType, string flag, out long bit)
    {
        bit = 0;
        if (!Enum.TryParse(enumType, flag, out var v) || v == null)
            return false;
        bit = Convert.ToInt64(v);
        return bit != 0;
    }
}
