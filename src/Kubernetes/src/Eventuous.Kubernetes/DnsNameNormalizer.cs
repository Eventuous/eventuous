// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Security.Cryptography;
using System.Text;

namespace Eventuous.Kubernetes;

/// <summary>
/// Maps logical IDs to deterministic DNS-safe resource names. Existing lowercase DNS-safe names are
/// preserved; other IDs receive a normalized prefix and a 64-bit case-sensitive discriminator.
/// </summary>
static class DnsNameNormalizer {
    // Kubernetes resource names are DNS subdomains, not the shorter DNS label format.
    const int MaxNameLength = 253;

    internal static string Normalize(string logicalId) {
        logicalId = Ensure.NotEmptyString(logicalId);
        if (IsDnsSafeName(logicalId)) return logicalId;

        var hash          = SHA256.HashData(Encoding.UTF8.GetBytes(logicalId));
        var discriminator = Convert.ToHexString(hash[..8]).ToLowerInvariant();
        var suffix        = $"-{discriminator}";
        var prefix        = NormalizeNamePrefix(logicalId, MaxNameLength - suffix.Length);
        return prefix + suffix;
    }

    static bool IsDnsSafeName(string value) {
        if (value.Length == 0 || value.Length > MaxNameLength) return false;
        if (!IsLowerCaseAlphaNumeric(value[0]) || !IsLowerCaseAlphaNumeric(value[^1])) return false;

        return value.All(IsLowerCaseDnsCharacter);
    }

    static string NormalizeNamePrefix(string logicalId, int maxLength) {
        var lower  = logicalId.ToLowerInvariant();
        var length = Math.Min(lower.Length, maxLength);
        var chars  = new char[length];

        for (var i = 0; i < length; i++) {
            var c = lower[i];
            chars[i] = IsLowerCaseDnsCharacter(c) ? c : '-';
        }

        var prefix = new string(chars).Trim('-', '.');
        return prefix.Length == 0 ? "lease" : prefix;
    }

    static bool IsLowerCaseDnsCharacter(char c) => IsLowerCaseAlphaNumeric(c) || c is '-' or '.';

    static bool IsLowerCaseAlphaNumeric(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';
}
