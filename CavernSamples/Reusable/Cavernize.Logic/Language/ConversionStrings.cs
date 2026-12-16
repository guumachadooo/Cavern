using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Language;

/// <summary>
/// Strings for the messages of the conversion process.
/// </summary>
public class ConversionStrings() : LocalizedCatalogBase<ConversionStrings>(new() {
    ["ErIRo"] = "The root file was invalid. It must have an extension.",
    ["ErCFo"] = "Convolution EQ file for the {0} channel was not found in this export ({1}).",
}) {
    /// <inheritdoc/>
    protected override LocalizedCatalogBase<ConversionStrings>[] GetTranslations() => [new ConversionStringsHU(), new ConversionStringsZH(), new ConversionStringsPT()];
}
