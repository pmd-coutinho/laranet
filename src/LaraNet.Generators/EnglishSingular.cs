using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace LaraNet.Generators;

// Doctrine Inflector's English singular rules, pinned by conformance/m21-laravel/composer.lock.
// The generator runs these at build time only.
// Copyright (c) 2006-2015 Doctrine Project
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of
// this software and associated documentation files (the "Software"), to deal in
// the Software without restriction, including without limitation the rights to
// use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies
// of the Software, and to permit persons to whom the Software is furnished to do
// so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
internal static class EnglishSingular
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Uninflected = new(@"^(?:" +
        @".*ss|clothes|data|fascia|fuchsia|galleria|mafia|militia|" +
        @"pants|petunia|sepia|trivia|utopia|\w+media|advice|aircraft|" +
        @"amoyese|art|audio|baggage|bison|borghese|bream|breeches|" +
        @"britches|buffalo|butter|cantus|carp|cattle|chassis|clippers|" +
        @"clothing|coal|cod|coitus|compensation|congoese|contretemps|coreopsis|" +
        @"corps|cotton|data|debris|deer|diabetes|djinn|education|" +
        @"eland|elk|emoji|equipment|evidence|faroese|feedback|fish|" +
        @"flounder|flour|foochowese|food|furniture|gallows|genevese|genoese|" +
        @"gilbertese|gold|headquarters|herpes|hijinks|homework|hottentotese|impatience|" +
        @"information|innings|jackanapes|jeans|jedi|kin|kiplingese|knowledge|" +
        @"kongoese|leather|love|lucchese|luggage|mackerel|Maltese|management|" +
        @"metadata|mews|money|moose|mumps|music|nankingese|news|" +
        @"nexus|niasese|nutrition|offspring|oil|patience|pekingese|piedmontese|" +
        @"pincers|pistoiese|plankton|pliers|pokemon|police|polish|portuguese|" +
        @"proceedings|progress|rabies|rain|research|rhinoceros|rice|salmon|" +
        @"sand|sarawakese|scissors|sea[- ]bass|series|shavese|shears|sheep|" +
        @"siemens|silk|sms|soap|social media|spam|species|staff|" +
        @"sugar|swine|talent|toothpaste|traffic|travel|trousers|trout|" +
        @"tuna|us|vermontese|vinegar|weather|wenchowese|wheat|whiting|" +
        @"wildebeest|wood|wool|yengeese)$", Options);

    private static readonly Dictionary<string, string> Irregular = new(StringComparer.OrdinalIgnoreCase)
    {
        ["abuses"] = "abuse",
        ["algae"] = "alga",
        ["atlases"] = "atlas",
        ["avalanches"] = "avalanche",
        ["axes"] = "axe",
        ["beefs"] = "beef",
        ["blouses"] = "blouse",
        ["brothers"] = "brother",
        ["brownies"] = "brownie",
        ["caches"] = "cache",
        ["cafes"] = "cafe",
        ["canvases"] = "canvas",
        ["caves"] = "cave",
        ["chateaux"] = "chateau",
        ["children"] = "child",
        ["cookies"] = "cookie",
        ["corpuses"] = "corpus",
        ["cows"] = "cow",
        ["criteria"] = "criterion",
        ["curricula"] = "curriculum",
        ["curves"] = "curve",
        ["demos"] = "demo",
        ["dice"] = "die",
        ["dominoes"] = "domino",
        ["echoes"] = "echo",
        ["emphases"] = "emphasis",
        ["epochs"] = "epoch",
        ["foes"] = "foe",
        ["feet"] = "foot",
        ["fungi"] = "fungus",
        ["ganglions"] = "ganglion",
        ["gases"] = "gas",
        ["genies"] = "genie",
        ["genera"] = "genus",
        ["geese"] = "goose",
        ["graffiti"] = "graffito",
        ["graves"] = "grave",
        ["hippopotami"] = "hippopotamus",
        ["hoaxes"] = "hoax",
        ["hoofs"] = "hoof",
        ["humans"] = "human",
        ["irises"] = "iris",
        ["larvae"] = "larva",
        ["leaves"] = "leaf",
        ["lenses"] = "lens",
        ["loaves"] = "loaf",
        ["men"] = "man",
        ["media"] = "medium",
        ["memoranda"] = "memorandum",
        ["monies"] = "money",
        ["mongooses"] = "mongoose",
        ["mottoes"] = "motto",
        ["moves"] = "move",
        ["mythoi"] = "mythos",
        ["neuroses"] = "neurosis",
        ["niches"] = "niche",
        ["niveaux"] = "niveau",
        ["nuclei"] = "nucleus",
        ["numina"] = "numen",
        ["nurseries"] = "nursery",
        ["oases"] = "oasis",
        ["occiputs"] = "occiput",
        ["octopuses"] = "octopus",
        ["opuses"] = "opus",
        ["oxen"] = "ox",
        ["passersby"] = "passerby",
        ["penises"] = "penis",
        ["people"] = "person",
        ["plateaux"] = "plateau",
        ["runners-up"] = "runner-up",
        ["safes"] = "safe",
        ["saves"] = "save",
        ["sexes"] = "sex",
        ["sieves"] = "sieve",
        ["soliloquies"] = "soliloquy",
        ["sons-in-law"] = "son-in-law",
        ["stadiums"] = "stadium",
        ["syllabi"] = "syllabus",
        ["testes"] = "testis",
        ["thieves"] = "thief",
        ["teeth"] = "tooth",
        ["tornadoes"] = "tornado",
        ["trilbys"] = "trilby",
        ["turfs"] = "turf",
        ["valves"] = "valve",
        ["volcanoes"] = "volcano",
        ["waves"] = "wave",
        ["zombies"] = "zombie",
    };

    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        (new Regex(@"(s)tatuses$", Options), "$1tatus"),
        (new Regex(@"(s)tatus$", Options), "$1tatus"),
        (new Regex(@"(c)ampus$", Options), "$1ampus"),
        (new Regex(@"^(.*)(menu)s$", Options), "$1$2"),
        (new Regex(@"(quiz)zes$", Options), "$1"),
        (new Regex(@"(matr)ices$", Options), "$1ix"),
        (new Regex(@"(vert|ind)ices$", Options), "$1ex"),
        (new Regex(@"^(ox)en", Options), "$1"),
        (new Regex(@"(alias)(es)*$", Options), "$1"),
        (new Regex(@"(buffal|her|potat|tomat|volcan)oes$", Options), "$1o"),
        (new Regex(@"(alumn|bacill|cact|foc|fung|nucle|radi|stimul|syllab|termin|viri?)i$", Options), "$1us"),
        (new Regex(@"([ftw]ax)es", Options), "$1"),
        (new Regex(@"(analys|ax|cris|test|thes)es$", Options), "$1is"),
        (new Regex(@"(shoe|slave)s$", Options), "$1"),
        (new Regex(@"(o)es$", Options), "$1"),
        (new Regex(@"ouses$", Options), "ouse"),
        (new Regex(@"([^a])uses$", Options), "$1us"),
        (new Regex(@"([m|l])ice$", Options), "$1ouse"),
        (new Regex(@"(x|ch|ss|sh)es$", Options), "$1"),
        (new Regex(@"(m)ovies$", Options), "$1ovie"),
        (new Regex(@"(s)eries$", Options), "$1eries"),
        (new Regex(@"([^aeiouy]|qu)ies$", Options), "$1y"),
        (new Regex(@"([lr])ves$", Options), "$1f"),
        (new Regex(@"(tive)s$", Options), "$1"),
        (new Regex(@"(hive)s$", Options), "$1"),
        (new Regex(@"(drive)s$", Options), "$1"),
        (new Regex(@"(dive)s$", Options), "$1"),
        (new Regex(@"(olive)s$", Options), "$1"),
        (new Regex(@"([^fo])ves$", Options), "$1fe"),
        (new Regex(@"(^analy)ses$", Options), "$1sis"),
        (new Regex(@"(analy|diagno|^ba|(p)arenthe|(p)rogno|(s)ynop|(t)he)ses$", Options), "$1$2sis"),
        (new Regex(@"(tax)a$", Options), "$1on"),
        (new Regex(@"(c)riteria$", Options), "$1riterion"),
        (new Regex(@"([ti])a(?<!regatta)$", Options), "$1um"),
        (new Regex(@"(p)eople$", Options), "$1erson"),
        (new Regex(@"(m)en$", Options), "$1an"),
        (new Regex(@"(c)hildren$", Options), "$1hild"),
        (new Regex(@"(f)eet$", Options), "$1oot"),
        (new Regex(@"(n)ews$", Options), "$1ews"),
        (new Regex(@"eaus$", Options), "eau"),
        (new Regex(@"^tights$", Options), "tights"),
        (new Regex(@"^shorts$", Options), "shorts"),
        (new Regex(@"s$", Options), ""),
    ];

    internal static string Inflect(string word)
    {
        if (word.Length == 0 || Uninflected.IsMatch(word)) return word;
        if (!Irregular.TryGetValue(word, out var singular))
        {
            singular = word;
            foreach (var (pattern, replacement) in Rules)
            {
                if (!pattern.IsMatch(word)) continue;
                singular = pattern.Replace(word, replacement);
                break;
            }
        }
        if (word == word.ToUpperInvariant()) return singular.ToUpperInvariant();
        return char.IsUpper(word[0]) ? char.ToUpperInvariant(singular[0]) + singular.Substring(1) : singular;
    }
}
