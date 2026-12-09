// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

namespace EdFi.DataManagementService.Core.Model;

internal sealed class ParsedQuery
{
    /// <summary>Every decoded occurrence in wire order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Pairs { get; }

    /// <summary>Occurrences grouped by first decoded spelling, in order of first appearance.</summary>
    public ILookup<string, KeyValuePair<string, string>> Groups { get; }

    /// <summary>
    /// Case-insensitive lookup for controls. Enumerating it for filters yields the spelling and
    /// value of the final occurrence of each name, in group order.
    /// </summary>
    public IReadOnlyDictionary<string, string> FinalValues { get; }

    private ParsedQuery(List<KeyValuePair<string, string>> pairs)
    {
        Pairs = pairs;
        Groups = pairs.ToLookup(pair => pair.Key, StringComparer.OrdinalIgnoreCase);

        var finalValues = new OrderedDictionary<string, string>(
            Groups.Count,
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var group in Groups)
        {
            var (name, value) = group.Last();
            finalValues.Add(name, value);
        }
        FinalValues = finalValues;
    }

    public static ParsedQuery Parse(string queryString)
    {
        ReadOnlySpan<char> query = queryString.AsSpan(queryString.StartsWith('?') ? 1 : 0);
        List<KeyValuePair<string, string>> pairs = [];

        foreach (Range range in query.Split('&'))
        {
            ReadOnlySpan<char> segment = query[range];
            if (segment.IsEmpty)
            {
                continue;
            }

            int separator = segment.IndexOf('=');
            ReadOnlySpan<char> name = separator < 0 ? segment : segment[..separator];
            string value = separator < 0 ? string.Empty : Decode(segment[(separator + 1)..]);
            pairs.Add(new(Decode(name), value));
        }

        return new ParsedQuery(pairs);
    }

    private static string Decode(ReadOnlySpan<char> component) =>
        Uri.UnescapeDataString(component.ToString().Replace('+', ' '));
}
