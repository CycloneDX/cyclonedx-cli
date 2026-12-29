// This file is part of CycloneDX CLI Tool
//
// Licensed under the Apache License, Version 2.0 (the “License”);
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an “AS IS” BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
//
// SPDX-License-Identifier: Apache-2.0
// Copyright (c) OWASP Foundation. All Rights Reserved.
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.NamingConventionBinder;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace CycloneDX.Cli.Commands
{
    internal static class SracCommand
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        };

        public static void Configure(RootCommand rootCommand)
        {
            var command = new Command("srac", "Validate and correlate an SRAC sidecar with a CycloneDX BOM");

            var validate = new Command("validate", "Validate an SRAC sidecar document");
            validate.Add(new Option<string>("--assertions", "SRAC JSON sidecar filename") { IsRequired = true });
            validate.Add(new Option<string>("--assertions-sha256", "Expected SHA-256 digest of the sidecar"));
            validate.Handler = CommandHandler.Create<ValidateSracOptions>(Validate);
            command.Add(validate);

            var correlate = new Command("correlate", "Correlate SRAC assertions with components in a CycloneDX JSON BOM");
            correlate.Add(new Option<string>("--input-file", "CycloneDX JSON BOM filename") { IsRequired = true });
            correlate.Add(new Option<string>("--assertions", "SRAC JSON sidecar filename") { IsRequired = true });
            correlate.Add(new Option<string>("--output-file", "Correlation report filename, or - for stdout"));
            correlate.Add(new Option<string>("--assertions-sha256", "Expected SHA-256 digest of the sidecar"));
            correlate.Handler = CommandHandler.Create<CorrelateSracOptions>(Correlate);
            command.Add(correlate);

            rootCommand.Add(command);
        }

        private static async Task<int> Validate(ValidateSracOptions options)
        {
            try
            {
                var input = ReadDocument(options.Assertions, options.AssertionsSha256);
                ValidateAssertions(input.Assertions);
                await Console.Out.WriteLineAsync($"SRAC document {input.DocumentId} is valid (SHA-256 {input.Digest}).").ConfigureAwait(false);
                return (int)ExitCode.Ok;
            }
            catch (Exception exception) when (exception is IOException || exception is JsonException || exception is InvalidDataException || exception is CryptographicException)
            {
                await Console.Error.WriteLineAsync($"SRAC validation failed: {exception.Message}").ConfigureAwait(false);
                return (int)ExitCode.ParameterValidationError;
            }
        }

        private static async Task<int> Correlate(CorrelateSracOptions options)
        {
            try
            {
                var assertionDocument = ReadDocument(options.Assertions, options.AssertionsSha256);
                var bomBytes = File.ReadAllBytes(options.InputFile);
                using var bomJson = JsonDocument.Parse(bomBytes);
                var bomComponents = ReadBomComponents(bomJson.RootElement);
                var results = new List<AssertionResult>();
                var assertionIds = assertionDocument.Assertions
                    .Where(assertion => assertion.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    .Select(assertion => assertion.GetProperty("id").GetString())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .GroupBy(id => id, StringComparer.Ordinal)
                    .Where(group => group.Count() > 1)
                    .Select(group => group.Key)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var assertion in assertionDocument.Assertions)
                {
                    results.Add(CorrelateAssertion(assertion, bomComponents, assertionIds));
                }

                var report = new CorrelationReport
                {
                    Schema = "urn:cyclonedx:srac-correlation-report:1",
                    ReportVersion = "1.0.0",
                    DocumentId = assertionDocument.DocumentId,
                    Inputs = new InputDigests
                    {
                        BomSha256 = Convert.ToHexString(SHA256.HashData(bomBytes)).ToLowerInvariant(),
                        AssertionsSha256 = assertionDocument.Digest,
                    },
                    Summary = new CorrelationSummary
                    {
                        Matched = results.Count(result => result.State == "matched"),
                        Unmatched = results.Count(result => result.State == "unmatched"),
                        Ambiguous = results.Count(result => result.State == "ambiguous"),
                        Invalid = results.Count(result => result.State == "invalid"),
                        Stale = results.Count(result => result.State == "stale"),
                    },
                    AuthorityBoundary = "Assertions are externally authored; this command validates and correlates only.",
                    Results = results,
                };

                var output = JsonSerializer.Serialize(report, JsonOptions) + Environment.NewLine;
                if (options.OutputFile == "-")
                {
                    await Console.Out.WriteAsync(output).ConfigureAwait(false);
                }
                else
                {
                    File.WriteAllText(options.OutputFile, output);
                }

                var failedClosed = results.Any(result => result.State != "matched");
                if (failedClosed)
                {
                    await Console.Error.WriteLineAsync("SRAC correlation contains non-matched assertions; see the report. Exiting with a non-zero status.").ConfigureAwait(false);
                    return (int)ExitCode.OkFail;
                }

                await Console.Out.WriteLineAsync("All SRAC assertions matched a BOM component.").ConfigureAwait(false);
                return (int)ExitCode.Ok;
            }
            catch (Exception exception) when (exception is IOException || exception is JsonException || exception is InvalidDataException || exception is CryptographicException)
            {
                await Console.Error.WriteLineAsync($"SRAC correlation failed: {exception.Message}").ConfigureAwait(false);
                return (int)ExitCode.ParameterValidationError;
            }
        }

        private static AssertionDocument ReadDocument(string path, string expectedSha256)
        {
            var bytes = File.ReadAllBytes(path);
            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedSha256) && !string.Equals(NormalizeDigest(expectedSha256), digest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The SRAC sidecar SHA-256 does not match --assertions-sha256.");
            }

            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("documentId", out var documentId) || documentId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(documentId.GetString()))
            {
                throw new InvalidDataException("documentId is required.");
            }
            if (!root.TryGetProperty("assertions", out var assertions) || assertions.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("assertions must be an array.");
            }
            if (root.TryGetProperty("generatedAt", out var generatedAt) && (generatedAt.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(generatedAt.GetString(), out _)))
            {
                throw new InvalidDataException("generatedAt must be a valid timestamp when present.");
            }

            return new AssertionDocument(documentId.GetString(), assertions.EnumerateArray().Select(assertion => assertion.Clone()).ToList(), digest);
        }

        private static void ValidateAssertions(List<JsonElement> assertions)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < assertions.Count; index++)
            {
                var assertion = assertions[index];
                var location = $"assertions[{index}]";
                if (assertion.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException($"{location} must be an object.");
                }
                var id = ReadString(assertion, "id");
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                {
                    throw new InvalidDataException($"{location}.id must be non-empty and unique.");
                }
                if (string.IsNullOrWhiteSpace(ReadString(assertion, "safetyRelevance")))
                {
                    throw new InvalidDataException($"{location}.safetyRelevance is required.");
                }
                if (!assertion.TryGetProperty("component", out var component) || component.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException($"{location}.component must be an object.");
                }
                var hasIdentity = !string.IsNullOrWhiteSpace(ReadString(component, "bomRef")) ||
                    !string.IsNullOrWhiteSpace(ReadString(component, "purl")) ||
                    !string.IsNullOrWhiteSpace(ReadString(component, "digest"));
                if (!hasIdentity)
                {
                    throw new InvalidDataException($"{location}.component must provide bomRef, purl, or digest.");
                }
                var digest = ReadString(component, "digest");
                if (!string.IsNullOrWhiteSpace(digest) && !IsSha256Digest(digest))
                {
                    throw new InvalidDataException($"{location}.component.digest must use sha256:<64 hexadecimal characters>.");
                }
            }
        }

        private static List<BomComponent> ReadBomComponents(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The BOM root must be a JSON object.");
            }
            if (!root.TryGetProperty("bomFormat", out var bomFormat) || bomFormat.ValueKind != JsonValueKind.String || !string.Equals(bomFormat.GetString(), "CycloneDX", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The input file must be a CycloneDX JSON BOM.");
            }
            var components = new List<BomComponent>();
            if (root.TryGetProperty("components", out var rootComponents))
            {
                ReadComponents(rootComponents, components);
            }
            return components;
        }

        private static void ReadComponents(JsonElement values, List<BomComponent> components)
        {
            if (values.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("BOM components must be an array.");
            }
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var hashes = new List<string>();
                if (value.TryGetProperty("hashes", out var hashValues) && hashValues.ValueKind == JsonValueKind.Array)
                {
                    foreach (var hash in hashValues.EnumerateArray())
                    {
                        if (hash.ValueKind == JsonValueKind.Object &&
                            hash.TryGetProperty("alg", out var algorithm) && algorithm.ValueKind == JsonValueKind.String &&
                            hash.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String &&
                            string.Equals(algorithm.GetString(), "SHA-256", StringComparison.OrdinalIgnoreCase))
                        {
                            hashes.Add(content.GetString());
                        }
                    }
                }

                components.Add(new BomComponent
                {
                    BomRef = ReadString(value, "bom-ref"),
                    Purl = ReadString(value, "purl"),
                    Version = ReadString(value, "version"),
                    Sha256 = hashes,
                });
                if (value.TryGetProperty("components", out var nestedComponents))
                {
                    ReadComponents(nestedComponents, components);
                }
            }
        }

        private static AssertionResult CorrelateAssertion(JsonElement assertion, List<BomComponent> components, HashSet<string> duplicateIds)
        {
            var id = ReadString(assertion, "id");
            if (assertion.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(id) || duplicateIds.Contains(id) || string.IsNullOrWhiteSpace(ReadString(assertion, "safetyRelevance")))
            {
                return Invalid(assertion, id, "Assertion must be an object with a unique id and non-empty safetyRelevance.");
            }

            if (!assertion.TryGetProperty("component", out var component) || component.ValueKind != JsonValueKind.Object)
            {
                return Invalid(assertion, id, "component must be an object.");
            }

            var bomRef = ReadString(component, "bomRef");
            var purl = ReadString(component, "purl");
            var version = ReadString(component, "version");
            var digest = ReadString(component, "digest");
            if (string.IsNullOrWhiteSpace(bomRef) && string.IsNullOrWhiteSpace(purl) && string.IsNullOrWhiteSpace(digest))
            {
                return Invalid(assertion, id, "component must provide bomRef, purl, or digest; name-only matching is not supported.");
            }
            if (!string.IsNullOrWhiteSpace(digest) && !IsSha256Digest(digest))
            {
                return Invalid(assertion, id, "component.digest must use sha256:<64 hexadecimal characters>.");
            }

            var bomRefMatches = string.IsNullOrWhiteSpace(bomRef) ? new List<BomComponent>() : components.Where(item => item.BomRef == bomRef).ToList();
            if (!string.IsNullOrWhiteSpace(bomRef) && bomRefMatches.Count == 0)
            {
                return Invalid(assertion, id, "component.bomRef does not resolve in the supplied BOM.");
            }
            if (bomRefMatches.Count > 1)
            {
                return Result(assertion, id, "ambiguous", "component.bomRef resolves to multiple BOM components.", "bom-ref", null);
            }

            var purlMatches = string.IsNullOrWhiteSpace(purl) ? new List<BomComponent>() : components.Where(item => item.Purl == purl).ToList();
            if (bomRefMatches.Count == 1 && !string.IsNullOrWhiteSpace(purl) && bomRefMatches[0].Purl != purl)
            {
                return Result(assertion, id, "stale", "The bom-ref resolves, but the asserted pURL differs from the BOM component.", "bom-ref", bomRefMatches[0]);
            }

            var exactCandidates = !string.IsNullOrWhiteSpace(digest)
                ? components.Where(item => item.Sha256.Any(hash => string.Equals(hash, digest.Substring("sha256:".Length), StringComparison.OrdinalIgnoreCase))).ToList()
                : bomRefMatches.Count == 1
                    ? bomRefMatches
                    : purlMatches;

            if (!string.IsNullOrWhiteSpace(digest) && exactCandidates.Count == 0)
            {
                var staleCandidate = bomRefMatches.Count == 1 ? bomRefMatches[0] : purlMatches.Count == 1 ? purlMatches[0] : null;
                return staleCandidate is null
                    ? Result(assertion, id, "unmatched", "No BOM component has the asserted SHA-256 digest.", null, null)
                    : Result(assertion, id, "stale", "The referenced BOM component has a different SHA-256 digest.", bomRefMatches.Count == 1 ? "bom-ref" : "purl", staleCandidate);
            }

            if (exactCandidates.Count == 0 && !string.IsNullOrWhiteSpace(purl))
            {
                var versionCandidates = components.Where(item => SamePurlWithoutVersion(item.Purl, purl)).ToList();
                if (versionCandidates.Count == 1)
                {
                    return Result(assertion, id, "stale", "The package URL identifies a different component version in the BOM.", "purl", versionCandidates[0]);
                }
                if (versionCandidates.Count > 1)
                {
                    return Result(assertion, id, "ambiguous", "The package URL without its version identifies multiple BOM components.", "purl", null);
                }
            }

            if (exactCandidates.Count == 0)
            {
                return Result(assertion, id, "unmatched", "No BOM component matches the supplied stable identity.", null, null);
            }
            if (exactCandidates.Count > 1)
            {
                return Result(assertion, id, "ambiguous", "The asserted identity matches multiple BOM components.", !string.IsNullOrWhiteSpace(digest) ? "sha256" : !string.IsNullOrWhiteSpace(bomRef) ? "bom-ref" : "purl", null);
            }

            var candidate = exactCandidates[0];
            if (!string.IsNullOrWhiteSpace(bomRef) && candidate.BomRef != bomRef)
            {
                return Result(assertion, id, "invalid", "The supplied digest and bomRef identify different BOM components.", null, null);
            }
            if (!string.IsNullOrWhiteSpace(version) && candidate.Version != version)
            {
                return Result(assertion, id, "stale", "The referenced BOM component has a different version.", !string.IsNullOrWhiteSpace(bomRef) ? "bom-ref" : "purl", candidate);
            }
            if (!string.IsNullOrWhiteSpace(digest) && !candidate.Sha256.Any(hash => string.Equals(hash, digest.Substring("sha256:".Length), StringComparison.OrdinalIgnoreCase)))
            {
                return Result(assertion, id, "stale", "The referenced BOM component has a different SHA-256 digest.", !string.IsNullOrWhiteSpace(bomRef) ? "bom-ref" : "purl", candidate);
            }
            if (!string.IsNullOrWhiteSpace(purl) && candidate.Purl != purl)
            {
                return Result(assertion, id, "stale", "The resolved component has a different pURL.", !string.IsNullOrWhiteSpace(digest) ? "sha256" : "bom-ref", candidate);
            }

            return Result(assertion, id, "matched", null, !string.IsNullOrWhiteSpace(digest) ? "sha256" : !string.IsNullOrWhiteSpace(bomRef) ? "bom-ref" : "purl", candidate);
        }

        private static AssertionResult Invalid(JsonElement assertion, string id, string reason) => Result(assertion, id, "invalid", reason, null, null);

        private static AssertionResult Result(JsonElement assertion, string id, string state, string reason, string rule, BomComponent component) => new AssertionResult
        {
            AssertionId = id,
            State = state,
            Reason = reason,
            CorrelationRule = rule,
            Component = component is null ? null : new ComponentIdentity
            {
                BomRef = component.BomRef,
                Purl = component.Purl,
                Version = component.Version,
                Sha256 = component.Sha256.OrderBy(hash => hash, StringComparer.Ordinal).FirstOrDefault(),
            },
            Assertion = assertion,
        };

        private static string ReadString(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static string NormalizeDigest(string value) => value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value.Substring("sha256:".Length) : value;

        private static bool IsSha256Digest(string value)
        {
            var normalized = NormalizeDigest(value);
            return normalized.Length == 64 && normalized.All(Uri.IsHexDigit);
        }

        private static bool SamePurlWithoutVersion(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }
            return string.Equals(RemovePurlVersion(left), RemovePurlVersion(right), StringComparison.Ordinal);
        }

        private static string RemovePurlVersion(string purl)
        {
            var suffix = purl.IndexOfAny(new[] { '?', '#' });
            var identity = suffix < 0 ? purl : purl.Substring(0, suffix);
            var separator = identity.LastIndexOf('@');
            var lastSlash = identity.LastIndexOf('/');
            if (separator > lastSlash)
            {
                identity = identity.Substring(0, separator);
            }
            return identity;
        }

        private sealed class ValidateSracOptions
        {
            public string Assertions { get; set; }
            public string AssertionsSha256 { get; set; }
        }

        private sealed class CorrelateSracOptions
        {
            public string InputFile { get; set; }
            public string Assertions { get; set; }
            public string OutputFile { get; set; } = "srac-enrichment.json";
            public string AssertionsSha256 { get; set; }
        }

        private sealed class AssertionDocument
        {
            public AssertionDocument(string documentId, List<JsonElement> assertions, string digest)
            {
                DocumentId = documentId;
                Assertions = assertions;
                Digest = digest;
            }
            public string DocumentId { get; }
            public List<JsonElement> Assertions { get; }
            public string Digest { get; }
        }

        private sealed class BomComponent
        {
            public string BomRef { get; set; }
            public string Purl { get; set; }
            public string Version { get; set; }
            public List<string> Sha256 { get; set; }
        }

        private sealed class CorrelationReport
        {
            public string Schema { get; set; }
            public string ReportVersion { get; set; }
            public string DocumentId { get; set; }
            public InputDigests Inputs { get; set; }
            public CorrelationSummary Summary { get; set; }
            public string AuthorityBoundary { get; set; }
            public List<AssertionResult> Results { get; set; }
        }

        private sealed class InputDigests
        {
            public string BomSha256 { get; set; }
            public string AssertionsSha256 { get; set; }
        }

        private sealed class CorrelationSummary
        {
            public int Matched { get; set; }
            public int Unmatched { get; set; }
            public int Ambiguous { get; set; }
            public int Invalid { get; set; }
            public int Stale { get; set; }
        }

        private sealed class AssertionResult
        {
            public string AssertionId { get; set; }
            public string State { get; set; }
            public string Reason { get; set; }
            public string CorrelationRule { get; set; }
            public ComponentIdentity Component { get; set; }
            public JsonElement Assertion { get; set; }
        }

        private sealed class ComponentIdentity
        {
            public string BomRef { get; set; }
            public string Purl { get; set; }
            public string Version { get; set; }
            public string Sha256 { get; set; }
        }
    }
}
