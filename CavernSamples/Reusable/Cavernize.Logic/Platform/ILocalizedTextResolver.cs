#nullable enable

using System.Globalization;

namespace Cavernize.Logic.Platform;

/// <summary>
/// Resolves localized strings and formatted templates by key.
/// </summary>
public interface ILocalizedTextResolver {
    /// <summary>
    /// Resolves a localized string for <paramref name="key"/>.
    /// </summary>
    string Resolve(string key);

    /// <summary>
    /// Resolves a localized format template for <paramref name="key"/> and formats it with <paramref name="args"/>.
    /// </summary>
    string ResolveFormat(string key, params object?[] args);
}

/// <summary>
/// Global localization settings for <see cref="LocalizedCatalogBase{T}"/> catalogs.
/// </summary>
public static class LogicLocalizationSettings {
    /// <summary>
    /// Optional BCP-47 culture override (e.g., <c>pt-BR</c>, <c>hu-HU</c>, <c>zh-CN</c>). When unset, <see cref="CultureInfo.CurrentUICulture"/> is used.
    /// </summary>
    public static string? CultureOverride { get; set; }
}

/// <summary>
/// Stores translations of a set of language strings. Derived classes provide the base English dictionary,
/// and locale subclasses override <see cref="CultureCode"/> and <see cref="ApplyTranslation"/> via <see cref="Set(string, string)"/>.
/// </summary>
/// <remarks>Always use through <see cref="Active"/>, otherwise the base English dictionary is used.</remarks>
public abstract class LocalizedCatalogBase<T> where T : LocalizedCatalogBase<T>, new() {
    static readonly object activeSync = new();
    static T? active;

    Dictionary<string, string> language;

    /// <summary>
    /// Gets a translation by <paramref name="key"/>.
    /// </summary>
    public string this[string key] => language[key];

    /// <summary>
    /// Gets all translation keys in this catalog.
    /// </summary>
    public IEnumerable<string> Keys => language.Keys;

    /// <summary>
    /// BCP-47 culture code of this translation.
    /// </summary>
    protected virtual string CultureCode => "en-US";

    /// <summary>
    /// Active translation instance for the current or overridden UI culture.
    /// </summary>
    public static T Active {
        get {
            T? current = Volatile.Read(ref active);
            if (current != null) {
                return current;
            }
            lock (activeSync) {
                current = active;
                if (current == null) {
                    T created = new();
                    created.Initialize();
                    Volatile.Write(ref active, created);
                    return created;
                }
                return current;
            }
        }
    }

    /// <summary>
    /// Clears the cached active translation so the next access loads <see cref="LogicLocalizationSettings.CultureOverride"/>.
    /// </summary>
    public static void Reload() {
        lock (activeSync) {
            Volatile.Write(ref active, null);
        }
    }

    /// <summary>
    /// Sets up the localization dictionary for this catalog.
    /// </summary>
    protected LocalizedCatalogBase(Dictionary<string, string> language) =>
        this.language = language ?? throw new ArgumentNullException(nameof(language));

    /// <summary>
    /// Returns one instance for each available translation subclass.
    /// </summary>
    protected abstract LocalizedCatalogBase<T>[] GetTranslations();

    /// <summary>
    /// Overwrites base translations using <see cref="Set(string, string)"/> calls.
    /// </summary>
    protected virtual void ApplyTranslation() { }

    /// <summary>
    /// Translates an existing <paramref name="key"/> to <paramref name="value"/>.
    /// </summary>
    protected void Set(string key, string value) {
        if (language.ContainsKey(key)) {
            language[key] = value;
        } else {
            throw new KeyNotFoundException($"Translation key '{key}' does not exist in {typeof(T).Name}.");
        }
    }

    void Initialize() {
        string? overrideCulture = LogicLocalizationSettings.CultureOverride;
        string targetCulture = !string.IsNullOrEmpty(overrideCulture)
            ? overrideCulture
            : CultureInfo.CurrentUICulture.Name;

        LocalizedCatalogBase<T>[] translations = GetTranslations();
        for (int i = 0; i < translations.Length; i++) {
            if (string.Equals(translations[i].CultureCode, targetCulture, StringComparison.OrdinalIgnoreCase)) {
                translations[i].ApplyTranslation();
                language = translations[i].language;
                return;
            }
        }

        string twoLetter = targetCulture.Split('-')[0];
        for (int i = 0; i < translations.Length; i++) {
            if (translations[i].CultureCode.Split('-')[0].Equals(twoLetter, StringComparison.OrdinalIgnoreCase)) {
                translations[i].ApplyTranslation();
                language = translations[i].language;
                return;
            }
        }
    }
}
