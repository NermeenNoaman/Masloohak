using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Entities;

namespace Masloohak.Infrastructure.Utils
{
    /// <summary>
    /// Parses the product's language-specific feature text (Product.FeatureEn / Product.FeatureAr -
    /// JSON / key-value text / malformed / empty) plus ProductName and the structured Product fields
    /// into a normalized, deduplicated list of ProductFeatureDto for the Product Details "Features"
    /// section.
    ///
    /// Source priority (highest wins per canonical feature key), per the approved design:
    ///   1. Structured Product fields   (Product.Brand, Product.ModelNumber)
    ///   2. Feature text, normalized key/value (JSON object, else "Key: Value" text lines) - taken
    ///      from Product.FeatureAr when lang is "ar", otherwise Product.FeatureEn
    ///   3. ProductName fallback extraction (only fills keys still missing after 1 and 2)
    ///
    /// This is intentionally NOT a fixed schema: only canonical keys that were actually found for a
    /// given product are returned. Unknown/unmapped Feature-text keys are dropped rather than guessed
    /// at - extend KeyAliasMap below as new Feature-text formats are discovered.
    /// </summary>
    public static class ProductFeatureParser
    {
        // ================================================================
        // Canonical feature catalogue: stable Key (frontend contract), English/Arabic display Label,
        // and a display Priority (lower = shown first), matching PART 2's "high-value features" list.
        // Adding a new category later = adding one more entry here + alias rows below - no schema
        // migration, nothing else changes.
        // ================================================================
        private sealed record CanonicalFeatureDefinition(string Key, string LabelEn, string LabelAr, int Priority);

        private static readonly List<CanonicalFeatureDefinition> CanonicalFeatures = new()
        {
            new("Brand", "Brand", "العلامة التجارية", 10),
            new("ModelName", "Model Name", "اسم الطراز", 20),
            new("ModelNumber", "Model Number", "رقم الموديل", 30),
            new("Capacity", "Capacity", "السعة", 40),
            new("CoolingCapacity", "Cooling Capacity", "قدرة التبريد", 50),
            new("CoolingType", "Cooling Type", "نوع التبريد", 60),
            new("Technology", "Technology", "التقنية", 70),
            new("Connectivity", "Connectivity", "الاتصال", 80),
            new("CompressorType", "Compressor Type", "نوع الضاغط", 90),
            new("Refrigerant", "Refrigerant", "مادة التبريد", 100),
            new("EnergyEfficiency", "Energy Efficiency (SEER)", "كفاءة الطاقة (SEER)", 110),
            new("Voltage", "Voltage", "الفولتية", 120),
            new("Power", "Power", "القدرة الكهربائية", 130),
            new("Color", "Color", "اللون", 140),
            new("Dimensions", "Dimensions", "الأبعاد", 150),
            new("NoiseLevel", "Noise Level", "مستوى الضوضاء", 160),
            new("InstallationType", "Installation Type", "طريقة التركيب", 170),
            new("ControlMethod", "Control Method", "طريقة التحكم", 180),
            new("SpecialFeatures", "Special Features", "مميزات خاصة", 190),
        };

        // ================================================================
        // Raw Feature-text key -> canonical key (or a sentinel below). Case-insensitive; Arabic
        // entries must match the source text exactly (Arabic has no case-folding to rely on).
        // Sentinels: "__Ignore" = known low-value metadata, deliberately dropped (ASIN, etc.).
        //            "__Depth"/"__Width"/"__Height" = combined into "Dimensions" after the main pass.
        // ================================================================
        private static readonly Dictionary<string, string> KeyAliasMap = new(StringComparer.OrdinalIgnoreCase)
        {
            // Brand
            ["brand"] = "Brand",
            ["manufacturer"] = "Brand",
            ["العلامة التجارية"] = "Brand",
            ["ماركة"] = "Brand",

            // Model Name / Number - kept as two distinct canonical keys (both listed as separate
            // high-value features in the spec), with de-duplication if they end up identical (see
            // BuildFeatures).
            ["model name"] = "ModelName",
            ["اسم الطراز"] = "ModelName",
            ["item model number"] = "ModelNumber",
            ["model number"] = "ModelNumber",
            ["رقم الموديل"] = "ModelNumber",
            // NOTE: "عامل النموذج" literally means "form factor", not model name/number. It was
            // grouped under "Model Number" in the spec's alias list, but real sample data (Example 2:
            // "عامل النموذج": "سبليت صغير" = "form factor: mini-split") shows it is NOT a model
            // identifier. Mapping it to ModelName would have produced a wrong/misleading feature, so
            // it is intentionally ignored here rather than followed literally - flagged in the report.
            ["عامل النموذج"] = "__Ignore",

            // Capacity (tons)
            ["capacity"] = "Capacity",
            ["السعة"] = "Capacity",

            // Cooling capacity (BTU)
            ["cooling power"] = "CoolingCapacity",
            ["cooling capacity"] = "CoolingCapacity",

            // Special features (free-text bucket)
            ["special features"] = "SpecialFeatures",
            ["features"] = "SpecialFeatures",
            ["ميزة خاصة"] = "SpecialFeatures",
            ["المميزات"] = "SpecialFeatures",
            ["الخصائص"] = "SpecialFeatures",

            // Dimensions
            ["product dimensions"] = "Dimensions",
            ["product depth"] = "__Depth",
            ["product width"] = "__Width",
            ["product height"] = "__Height",

            // Energy efficiency (SEER)
            ["seasonal energy efficiency ratio (seer)"] = "EnergyEfficiency",
            ["seer"] = "EnergyEfficiency",
            ["نسبة كفاءة الطاقة الموسمية (seer)"] = "EnergyEfficiency",

            // Color
            ["colour"] = "Color",
            ["color"] = "Color",
            ["اللون"] = "Color",

            // Voltage
            ["voltage"] = "Voltage",
            ["الفولت"] = "Voltage",
            ["الجهد"] = "Voltage",

            // Noise level
            ["noise level"] = "NoiseLevel",

            // Refrigerant
            ["refrigerant"] = "Refrigerant",
            ["refrigerant type"] = "Refrigerant",
            ["مادة التبريد"] = "Refrigerant",
            ["نوع غاز التبريد"] = "Refrigerant",

            // Technology
            ["technology"] = "Technology",
            ["التكنولوجيا"] = "Technology",
            ["التقنية"] = "Technology",

            // Compressor type
            ["compressor type"] = "CompressorType",
            ["نوع الضاغط"] = "CompressorType",

            // Installation type
            ["installation"] = "InstallationType",
            ["طريقة التركيب"] = "InstallationType",

            // Control method
            ["control method"] = "ControlMethod",
            ["طريقة التحكم"] = "ControlMethod",

            // Power / wattage
            ["wattage"] = "Power",
            ["power"] = "Power",
            ["مصدر الطاقة"] = "Power",

            // Explicitly low-priority metadata - dropped rather than shown (PART 2 requirement).
            ["asin"] = "__Ignore",
            ["date first available"] = "__Ignore",
            ["country of origin"] = "__Ignore",
            ["what's in the box"] = "__Ignore",
            ["model year"] = "__Ignore",
            ["material"] = "__Ignore",
            ["energy used"] = "__Ignore",
        };

        private static readonly string[] KnownBrands =
        {
            "LG", "Samsung", "Haier", "Hisense", "Gree", "Midea", "Aston", "Super General",
            "Carrier", "Sharp", "Panasonic", "TCL", "Toshiba", "Daikin", "Fresh", "Unionaire",
            "White Point", "Beko", "Electrolux"
        };

        private static readonly string[] KnownColors =
        {
            "White", "Black", "Silver", "Grey", "Gray", "Blue", "Red", "Beige"
        };

        /// <summary>
        /// Builds the final, ordered, deduplicated feature list for one product. Never throws for
        /// missing/malformed feature text - falls back to Product fields / ProductName, returning an
        /// empty list only if truly nothing useful is available.
        /// </summary>
        public static List<ProductFeatureDto> BuildFeatures(Product product, string lang)
        {
            var isAr = string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            // 1. Trusted structured Product fields (highest priority).
            if (!string.IsNullOrWhiteSpace(product.Brand))
                result["Brand"] = product.Brand.Trim();

            if (!string.IsNullOrWhiteSpace(product.ModelNumber))
                result["ModelNumber"] = product.ModelNumber.Trim();

            // 2. Feature text: JSON first, then "Key: Value" text lines. Language-specific source
            //    field (FeatureAr for "ar", FeatureEn otherwise) - mirrors the same language selection
            //    used below for ProductName. Never throws - malformed/empty feature text simply
            //    yields an empty raw dictionary and we fall through to ProductName.
            var featureText = isAr ? product.FeatureAr : product.FeatureEn;
            var rawSpecs = ParseSpecsToRawDictionary(featureText);
            ApplyRawFeatures(result, rawSpecs);

            // 3. ProductName fallback extraction - only fills keys still missing.
            var nameForExtraction = isAr && !string.IsNullOrWhiteSpace(product.ProductNameAr)
                ? product.ProductNameAr
                : product.ProductNameEn;

            foreach (var kvp in ExtractFeaturesFromProductName(nameForExtraction))
            {
                if (!result.ContainsKey(kvp.Key))
                    result[kvp.Key] = kvp.Value;
            }

            // De-duplication: if ModelName and ModelNumber ended up with the exact same value, keep
            // only ModelNumber (the more specific of the two canonical keys).
            if (result.TryGetValue("ModelName", out var modelName) &&
                result.TryGetValue("ModelNumber", out var modelNumber) &&
                string.Equals(modelName, modelNumber, StringComparison.OrdinalIgnoreCase))
            {
                result.Remove("ModelName");
            }

            // Build the final ordered list - only keys that were actually found.
            var features = new List<ProductFeatureDto>();
            foreach (var def in CanonicalFeatures.OrderBy(d => d.Priority))
            {
                if (result.TryGetValue(def.Key, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    features.Add(new ProductFeatureDto
                    {
                        Key = def.Key,
                        Label = isAr ? def.LabelAr : def.LabelEn,
                        Value = value
                    });
                }
            }

            return features;
        }

        // ================================================================
        // Feature-text parsing: JSON -> key/value text lines -> empty dictionary.
        // ================================================================
        private static Dictionary<string, string> ParseSpecsToRawDictionary(string? specs)
        {
            var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(specs))
                return raw;

            // 1. Try JSON object.
            try
            {
                using var doc = JsonDocument.Parse(specs);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var value = prop.Value.ValueKind switch
                        {
                            JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                            JsonValueKind.Number => prop.Value.ToString(),
                            JsonValueKind.True or JsonValueKind.False => prop.Value.GetBoolean().ToString(),
                            _ => prop.Value.ToString()
                        };

                        if (!string.IsNullOrWhiteSpace(value))
                            raw[prop.Name.Trim()] = value.Trim();
                    }

                    return raw; // valid JSON object handled - don't also run key/value line parsing
                }
            }
            catch (JsonException)
            {
                // Not JSON (or malformed) - fall through to key/value line parsing below.
            }

            // 2. "Key: Value" / "Key： Value" text lines (handles multiline/semi-structured feature
            //    text).
            var lines = specs.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var match = Regex.Match(line, @"^\s*(?<key>[^:：]{1,60}?)\s*[:：]\s*(?<value>.+?)\s*$");
                if (match.Success)
                {
                    var key = match.Groups["key"].Value.Trim();
                    var value = match.Groups["value"].Value.Trim();
                    if (key.Length > 0 && value.Length > 0)
                        raw[key] = value;
                }
            }

            return raw; // may be empty - caller falls back to ProductName/Product fields
        }

        private static void ApplyRawFeatures(Dictionary<string, string> result, Dictionary<string, string> rawSpecs)
        {
            string? depth = null, width = null, height = null;

            foreach (var kv in rawSpecs)
            {
                if (!KeyAliasMap.TryGetValue(kv.Key.Trim(), out var canonical))
                    continue; // unmapped/unknown key - deliberately dropped, not guessed at

                switch (canonical)
                {
                    case "__Ignore":
                        continue;
                    case "__Depth":
                        depth = kv.Value;
                        continue;
                    case "__Width":
                        width = kv.Value;
                        continue;
                    case "__Height":
                        height = kv.Value;
                        continue;
                }

                if (result.ContainsKey(canonical))
                    continue; // a higher-priority source already provided this feature

                result[canonical] = NormalizeFeatureValue(canonical, kv.Value);
            }

            if (!result.ContainsKey("Dimensions") && (depth != null || width != null || height != null))
            {
                var parts = new List<string>();
                if (width != null) parts.Add($"{CollapseWhitespace(width)}W");
                if (depth != null) parts.Add($"{CollapseWhitespace(depth)}D");
                if (height != null) parts.Add($"{CollapseWhitespace(height)}H");
                if (parts.Any())
                    result["Dimensions"] = string.Join(" x ", parts);
            }

            // A "Special features" free-text blob sometimes embeds a compressor type inline (e.g.
            // "... COMPRESSOR TYPE: ROTARY ...") instead of exposing its own key - recover it if so,
            // without overwriting an already-known CompressorType.
            if (result.TryGetValue("SpecialFeatures", out var specialFeatures))
                ExtractEmbeddedCompressorType(result, specialFeatures);
        }

        private static void ExtractEmbeddedCompressorType(Dictionary<string, string> result, string specialFeaturesRaw)
        {
            if (result.ContainsKey("CompressorType"))
                return;

            var match = Regex.Match(specialFeaturesRaw, @"compressor\s*type\s*[:\-]?\s*([A-Za-z]+)", RegexOptions.IgnoreCase);
            if (match.Success)
                result["CompressorType"] = CollapseWhitespace(match.Groups[1].Value);
        }

        private static string NormalizeFeatureValue(string canonicalKey, string rawValue)
        {
            return canonicalKey switch
            {
                "CoolingCapacity" => NormalizeCoolingCapacity(rawValue),
                "Capacity" => NormalizeCapacity(rawValue),
                "Color" => NormalizeColor(rawValue),
                _ => CollapseWhitespace(rawValue)
            };
        }

        // "18000 British Thermal Units" / "18,000 BTU" / "18000BTU" / "18K BTU" -> "18000 BTU".
        // Values that don't actually contain a BTU/"British Thermal Units" token (e.g. a capacity
        // already expressed in tons under this same key) are left untouched rather than guessed at.
        private static string NormalizeCoolingCapacity(string raw)
        {
            var text = raw.Trim();
            var match = Regex.Match(
                text,
                @"(?<num>\d{1,3}(?:,\d{3})*|\d+)(?<kilo>[kK])?\s*(?:BTU|British\s+Thermal\s+Units?)",
                RegexOptions.IgnoreCase);

            if (match.Success)
            {
                var numStr = match.Groups["num"].Value.Replace(",", "");
                if (double.TryParse(numStr, out var num))
                {
                    if (match.Groups["kilo"].Success)
                        num *= 1000;
                    return $"{(long)num} BTU";
                }
            }

            return CollapseWhitespace(text);
        }

        // "1.5 tons" -> "1.5 Ton". "1,5 tons" (Arabic-locale decimal comma, single digit after the
        // comma) -> "1.5 Ton". A comma followed by 3 digits is NOT treated as a decimal (that would be
        // a thousands separator on some other unit, not a plausible AC tonnage) - left untouched.
        // No BTU<->Ton conversion is ever performed (no established conversion rule in this project).
        private static string NormalizeCapacity(string raw)
        {
            var text = raw.Trim();

            var arabicDecimal = Regex.Match(text, @"^(?<int>\d+),(?<dec>\d)\s*ton", RegexOptions.IgnoreCase);
            if (arabicDecimal.Success)
                return $"{arabicDecimal.Groups["int"].Value}.{arabicDecimal.Groups["dec"].Value} Ton";

            var normal = Regex.Match(text, @"(?<num>\d+(?:\.\d+)?)\s*ton", RegexOptions.IgnoreCase);
            if (normal.Success)
                return $"{normal.Groups["num"].Value} Ton";

            return CollapseWhitespace(text);
        }

        // "white" -> "White" for Latin text only; Arabic/other scripts are returned unchanged (no
        // Latin casing rules apply, and we never translate values).
        private static string NormalizeColor(string raw)
        {
            var text = CollapseWhitespace(raw.Trim());
            if (text.Length == 0)
                return text;

            if (char.IsLetter(text[0]) && text[0] < 128)
                return char.ToUpperInvariant(text[0]) + text.Substring(1).ToLowerInvariant();

            return text;
        }

        private static string CollapseWhitespace(string s) => Regex.Replace(s, @"\s+", " ").Trim();

        // ================================================================
        // ProductName fallback extraction. Conservative by design: only recognizes a curated brand
        // list, a curated color list, and clearly-labeled tokens (BTU, WiFi, Inverter, Rotary/Scroll,
        // Hot/Cold wording). Model number extraction picks the LAST alphanumeric token that contains
        // both a letter and a digit and isn't a known brand/color/BTU value - it does not treat every
        // token in the name as a potential model number.
        // ================================================================
        private static Dictionary<string, string> ExtractFeaturesFromProductName(string? name)
        {
            var extracted = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(name))
                return extracted;

            var text = name.Trim();

            var brand = KnownBrands.FirstOrDefault(b => Regex.IsMatch(text, $@"\b{Regex.Escape(b)}\b", RegexOptions.IgnoreCase));
            if (brand != null)
                extracted["Brand"] = brand;

            var btuMatch = Regex.Match(text, @"(?<num>\d{1,3}(?:,\d{3})*|\d+)(?<kilo>[kK])?\s*BTU", RegexOptions.IgnoreCase);
            if (btuMatch.Success)
            {
                var numStr = btuMatch.Groups["num"].Value.Replace(",", "");
                if (double.TryParse(numStr, out var num))
                {
                    if (btuMatch.Groups["kilo"].Success)
                        num *= 1000;
                    extracted["CoolingCapacity"] = $"{(long)num} BTU";
                }
            }

            if (Regex.IsMatch(text, @"Hot\s*[/\\]?\s*Cold", RegexOptions.IgnoreCase))
                extracted["CoolingType"] = "Hot & Cold";
            else if (Regex.IsMatch(text, @"\bCold\s+Only\b|\bCool\s+Only\b", RegexOptions.IgnoreCase))
                extracted["CoolingType"] = "Cold Only";

            if (Regex.IsMatch(text, @"\bInverter\b", RegexOptions.IgnoreCase))
                extracted["Technology"] = "Inverter";

            if (Regex.IsMatch(text, @"\bWi-?Fi\b", RegexOptions.IgnoreCase))
                extracted["Connectivity"] = "WiFi";

            if (Regex.IsMatch(text, @"\bRotary\b", RegexOptions.IgnoreCase))
                extracted["CompressorType"] = "Rotary";
            else if (Regex.IsMatch(text, @"\bScroll\b", RegexOptions.IgnoreCase))
                extracted["CompressorType"] = "Scroll";

            var color = KnownColors.FirstOrDefault(c => Regex.IsMatch(text, $@"\b{Regex.Escape(c)}\b", RegexOptions.IgnoreCase));
            if (color != null)
                extracted["Color"] = color;

            var modelCandidates = Regex.Matches(text, @"[A-Za-z0-9][A-Za-z0-9\-\./]{4,}")
                .Select(m => m.Value)
                .Where(t => t.Any(char.IsDigit) && t.Any(char.IsLetter))
                .Where(t => !KnownColors.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Where(t => !KnownBrands.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Where(t => !Regex.IsMatch(t, @"^\d+[kK]?BTU$", RegexOptions.IgnoreCase))
                .ToList();

            if (modelCandidates.Any())
                extracted["ModelNumber"] = modelCandidates.Last();

            return extracted;
        }
    }
}