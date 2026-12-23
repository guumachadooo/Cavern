using System.Reflection;

namespace CavernizeAndroid.Services;

/// <summary>
/// Dynamic reflection target resolution and UI root candidate enumeration helpers
/// supporting <see cref="LiveDiagnosticBridgeService"/>.
/// </summary>
internal static class LiveBridgeReflectionHelper {
    internal const BindingFlags ReflectAny =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.IgnoreCase;

    internal const BindingFlags ReflectStatic =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.IgnoreCase;

    internal static int GetTypeHierarchyDepth(Type t) {
        int depth = 0;
        for (Type cur = t; cur != null; cur = cur.BaseType) depth++;
        return depth;
    }

    internal static int ScoreJsonArgMatch(System.Text.Json.JsonElement el, Type targetType) {
        Type u = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (u == typeof(object)) return -30;
        if (el.ValueKind == System.Text.Json.JsonValueKind.Null) return 15;
        if (u == typeof(string)) return el.ValueKind == System.Text.Json.JsonValueKind.String ? 50 : -20;
        if (u == typeof(bool)) return (el.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) ? 50 : -10;
        if (u.IsEnum) return el.ValueKind is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number ? 40 : -10;
        if (u == typeof(int) || u == typeof(long) || u == typeof(short) || u == typeof(byte) || u == typeof(uint) || u == typeof(ulong) || u == typeof(float) || u == typeof(double) || u == typeof(decimal)) {
            return el.ValueKind == System.Text.Json.JsonValueKind.Number ? 45 : -10;
        }
        if (u == typeof(CancellationToken)) return 10;
        return 20;
    }

    internal static object ParseEnumValue(System.Text.Json.JsonElement el, Type enumType) {
        if (el.ValueKind == System.Text.Json.JsonValueKind.String) {
            return Enum.Parse(enumType, el.GetString()!, ignoreCase: true);
        }
        TypeCode tc = Type.GetTypeCode(Enum.GetUnderlyingType(enumType));
        return tc switch {
            TypeCode.SByte => Enum.ToObject(enumType, el.GetSByte()),
            TypeCode.Byte => Enum.ToObject(enumType, el.GetByte()),
            TypeCode.Int16 => Enum.ToObject(enumType, el.GetInt16()),
            TypeCode.UInt16 => Enum.ToObject(enumType, el.GetUInt16()),
            TypeCode.Int32 => Enum.ToObject(enumType, el.GetInt32()),
            TypeCode.UInt32 => Enum.ToObject(enumType, el.GetUInt32()),
            TypeCode.Int64 => Enum.ToObject(enumType, el.GetInt64()),
            TypeCode.UInt64 => Enum.ToObject(enumType, el.GetUInt64()),
            _ => Enum.ToObject(enumType, el.GetInt64())
        };
    }

    internal static async Task<string> ReadBoundedAsync(System.IO.StreamReader reader, int maxChars, CancellationToken ct) {
        System.Text.StringBuilder sb = new(Math.Min(maxChars, 4096));
        char[] buf = new char[4096];
        bool truncated = false;
        while (true) {
            int n = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (sb.Length < maxChars) {
                int take = Math.Min(n, maxChars - sb.Length);
                sb.Append(buf, 0, take);
                if (take < n) truncated = true;
            } else {
                truncated = true;
            }
        }
        if (truncated) sb.Append("\n...[output truncated]");
        return sb.ToString();
    }

    internal static Type FindGenericTaskType(Type t) {
        for (Type cur = t; cur != null; cur = cur.BaseType) {
            if (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(Task<>)) {
                return cur;
            }
        }
        return null;
    }

    internal static PropertyInfo FindPropertySafe(Type type, string name, BindingFlags flags, bool requireWritable = false) {
        PropertyInfo best = null;
        foreach (PropertyInfo p in type.GetProperties(flags)) {
            if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) || p.GetIndexParameters().Length != 0) {
                continue;
            }
            if (requireWritable ? !p.CanWrite : !p.CanRead) {
                continue;
            }
            if (best == null || (best.DeclaringType != null && p.DeclaringType != null && p.DeclaringType.IsSubclassOf(best.DeclaringType))) {
                best = p;
            }
        }
        return best;
    }

    internal static FieldInfo FindFieldSafe(Type type, string name, BindingFlags flags, bool requireWritable = false) {
        FieldInfo best = null;
        foreach (FieldInfo f in type.GetFields(flags)) {
            if (!string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (requireWritable && (f.IsInitOnly || f.IsLiteral)) {
                continue;
            }
            if (best == null || (best.DeclaringType != null && f.DeclaringType != null && f.DeclaringType.IsSubclassOf(best.DeclaringType))) {
                best = f;
            }
        }
        return best;
    }

    internal static Type ResolveDynamicType(string typeName) {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        string clean = typeName.Trim();
        Type direct = Type.GetType(clean, throwOnError: false, ignoreCase: true);
        if (direct != null) return direct;
        Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
        foreach (Assembly asm in asms) {
            try {
                Type exact = asm.GetType(clean, throwOnError: false, ignoreCase: true);
                if (exact != null) return exact;
            } catch { /* Skip dynamic/unreadable assembly */ }
        }
        foreach (Assembly asm in asms) {
            Type[] types;
            try {
                types = asm.GetTypes();
            } catch (ReflectionTypeLoadException rtle) {
                types = rtle.Types.Where(t => t != null).ToArray();
            } catch {
                continue;
            }
            Type byShort = types.FirstOrDefault(t =>
                string.Equals(t.Name, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.FullName, clean, StringComparison.OrdinalIgnoreCase) ||
                (t.FullName?.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase) ?? false));
            if (byShort != null) return byShort;
        }
        return null;
    }

    internal static bool IsUiReflectionRoot(string rootName) =>
        (rootName ?? "").Trim().ToLowerInvariant() is
            "activity" or "main" or "this" or "dialogs" or "ui" or "uicontext" or "controllers" or "shellstate" or "state" or "musicrefs" or "settingsrefs";

    internal static IEnumerable<object> EnumerateReflectionCandidates(object target) {
        if (target == null) yield break;
        yield return target;
        if (target is MainActivity ma && ma.Ui != null) {
            if (ma.Ui.ShellState != null) yield return ma.Ui.ShellState;
            if (ma.Ui.MusicRefs != null) yield return ma.Ui.MusicRefs;
            if (ma.Ui.SettingsRefs != null) yield return ma.Ui.SettingsRefs;
            yield return ma.Ui;
        }
    }

    internal static bool TryReadReflectionMember(object target, Type targetType, string name, out object value, out Type valueType) {
        BindingFlags flags = target == null ? ReflectStatic : ReflectAny;
        PropertyInfo pi = FindPropertySafe(targetType, name, flags, requireWritable: false);
        if (pi != null) {
            value = pi.GetValue(pi.GetMethod?.IsStatic == true ? null : target);
            valueType = value?.GetType() ?? pi.PropertyType;
            return true;
        }
        FieldInfo fi = FindFieldSafe(targetType, name, flags, requireWritable: false);
        if (fi != null) {
            value = fi.GetValue(fi.IsStatic ? null : target);
            valueType = value?.GetType() ?? fi.FieldType;
            return true;
        }
        value = null;
        valueType = null;
        return false;
    }

    internal static (bool ok, object target, Type targetType, string error) ResolveReflectionTarget(
        ILiveBridgeAppHost host,
        AppSettingsStore store,
        string rootName,
        string typeName,
        string dotPath,
        Func<string, bool> isSecretSettingName) {
        object current = null;
        Type currentType = null;
        bool isStaticRoot = false;
        if (!string.IsNullOrWhiteSpace(rootName)) {
            current = string.Equals(rootName, "store", StringComparison.OrdinalIgnoreCase)
                ? store
                : host?.GetReflectionRoot(rootName);
            if (current == null) {
                return (false, null, null, $"Reflection root '{rootName}' unavailable (ensure MainActivity is open for UI roots).");
            }
            currentType = current.GetType();
        } else if (!string.IsNullOrWhiteSpace(typeName)) {
            currentType = ResolveDynamicType(typeName);
            if (currentType == null) {
                return (false, null, null, $"Type '{typeName}' not found in loaded assemblies.");
            }
            isStaticRoot = true;
        } else {
            return (false, null, null, "Provide either {root} or {type}.");
        }
        if (string.IsNullOrWhiteSpace(dotPath)) return (true, current, currentType, "");

        bool firstStaticStep = isStaticRoot;
        foreach (string seg in dotPath.Split('.', StringSplitOptions.RemoveEmptyEntries)) {
            if (isSecretSettingName(seg)) {
                return (false, null, null, $"Access denied: '{seg}' is a protected secret member.");
            }
            bool found = false;
            if (current == null) {
                if (!firstStaticStep) {
                    return (false, null, null, $"Intermediate segment before '{seg}' evaluated to null.");
                }
                if (TryReadReflectionMember(null, currentType, seg, out object nextVal, out Type nextType)) {
                    current = nextVal;
                    currentType = nextType;
                    firstStaticStep = false;
                    found = true;
                }
            } else {
                foreach (object cand in EnumerateReflectionCandidates(current)) {
                    if (TryReadReflectionMember(cand, cand.GetType(), seg, out object nextVal, out Type nextType)) {
                        current = nextVal;
                        currentType = nextType;
                        found = true;
                        break;
                    }
                }
            }
            if (!found) {
                return (false, null, null, $"Member '{seg}' not found on type '{currentType?.FullName ?? "<null>"}'.");
            }
        }
        return (true, current, currentType, "");
    }
}
