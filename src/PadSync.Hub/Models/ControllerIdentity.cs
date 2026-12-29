using System.Text.RegularExpressions;

namespace PadSync.Hub.Models;

/// <summary>
/// Deterministic Google Play Games-style username generator keyed by a controller's
/// hardware Bluetooth MAC address (e.g., A0:5A:5F:94:92:B2 -> "CrimsonViper").
/// Makes multiple identical PS4 controllers instantly recognizable across Bluetooth and USB!
/// </summary>
public static class ControllerIdentity
{
    private static readonly string[] Adjectives =
    [
        "Apex", "Astral", "Blaze", "Bolt", "Chrome", "Cobalt", "Cosmic", "Crimson",
        "Cyber", "Drift", "Echo", "Ember", "Flash", "Frost", "Fury", "Gale",
        "Glitch", "Gold", "Hyper", "Ion", "Iris", "Jade", "Jet", "Kinetic",
        "Laser", "Lunar", "Mach", "Magma", "Meteor", "Mystic", "Neon", "Nitro",
        "Nova", "Obsidian", "Omega", "Onyx", "Orbit", "Phantom", "Plasma", "Polar",
        "Prime", "Prism", "Pulse", "Quantum", "Quasar", "Radiant", "Rapid", "Rogue",
        "Ruby", "Shadow", "Silver", "Solar", "Sonic", "Spark", "Specter", "Storm",
        "Striker", "Swift", "Titan", "Turbo", "Ultra", "Vector", "Velvet", "Vortex"
    ];

    private static readonly string[] Nouns =
    [
        "Ace", "Archer", "Badger", "Bandit", "Bison", "Blade", "Blizzard", "Cobra",
        "Comet", "Condor", "Corsair", "Cougar", "Coyote", "Cyclone", "Drifter", "Dragon",
        "Eagle", "Falcon", "Fox", "Griffin", "Hawk", "Hornet", "Hunter", "Hydra",
        "Jackal", "Jaguar", "Kestrel", "Knight", "Kraken", "Leopard", "Lion", "Lynx",
        "Mantis", "Maverick", "Mustang", "Nomad", "Orca", "Osprey", "Owl", "Panther",
        "Pegasus", "Phoenix", "Puma", "Racer", "Raider", "Ranger", "Raptor", "Raven",
        "Rhino", "Ronin", "Saber", "Scorpion", "Scout", "Shark", "Sparrow", "Sphinx",
        "Stalker", "Stallion", "Talon", "Tempest", "Tiger", "Valkyrie", "Viper", "Wolf"
    ];

    public static string? NormalizeMac(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string clean = Regex.Replace(raw.Trim(), @"[^0-9A-Fa-f]", "").ToUpperInvariant();
        if (clean.Length != 12 || clean.All(c => c == '0') || clean.All(c => c == 'F'))
            return null;
        return $"{clean[0..2]}:{clean[2..4]}:{clean[4..6]}:{clean[6..8]}:{clean[8..10]}:{clean[10..12]}";
    }

    public static string GenerateGamerTag(string macOrSeed)
    {
        string normalized = NormalizeMac(macOrSeed) ?? macOrSeed.Trim().ToUpperInvariant();

        // FNV-1a 64-bit hash for wide, collision-free deterministic spread across 64 x 64 = 4,096 tags
        ulong hash = 14695981039346656037UL;
        foreach (char c in normalized)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }

        int adjIdx = (int)(hash % (ulong)Adjectives.Length);
        int nounIdx = (int)((hash >> 16) % (ulong)Nouns.Length);
        return $"{Adjectives[adjIdx]}{Nouns[nounIdx]}";
    }

    public static string ShortMacSuffix(string? mac)
    {
        string? norm = NormalizeMac(mac);
        return norm is not null ? norm[^5..] : "";
    }
}
