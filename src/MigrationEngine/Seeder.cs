namespace MigrationEngine;

/// <summary>
/// Generates the fictional source data. Fully deterministic: fixed word
/// lists, a fixed-seed PRNG, and timestamps derived from a fixed base date,
/// so two `seed` runs produce byte-identical source stores and every demo
/// or smoke test is reproducible.
///
/// All people, companies, and messages are invented. No real data anywhere.
/// </summary>
public static class Seeder
{
    public const int DefaultItemCount = 500;

    private static readonly DateTimeOffset BaseDate = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Mutation stamps sit after every seeded timestamp, so a delta sync sees exactly the mutated set.</summary>
    private static readonly DateTimeOffset MutationBase = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] FirstNames =
        { "Ava", "Liam", "Maya", "Noah", "Zoe", "Eli", "Nora", "Owen", "Ivy", "Lucas",
          "Mila", "Ethan", "Ruby", "Hugo", "Lena", "Omar", "Tara", "Felix", "Ines", "Marco" };

    private static readonly string[] LastNames =
        { "Sharma", "Patel", "Garcia", "Kim", "Novak", "Haddad", "Osei", "Larsen", "Costa", "Weber",
          "Nair", "Singh", "Brooks", "Fischer", "Ali", "Rossi", "Dubois", "Khan", "Berg", "Silva" };

    private static readonly string[] Domains =
        { "northwind.example", "contoso.example", "fabrikam.example", "adatum.example", "tailspin.example" };

    private static readonly string[] SubjectTopics =
        { "Quarterly planning", "Invoice follow-up", "Design review", "Release checklist", "Customer feedback",
          "Budget draft", "Hiring update", "Vendor contract", "Travel itinerary", "Project kickoff",
          "Status report", "Meeting notes", "Product roadmap", "Support escalation", "Training schedule" };

    private static readonly string[] BodyFragments =
        { "Please review the attached summary when you have a moment.",
          "The numbers were updated after the last sync with the team.",
          "Let me know if the proposed timeline still works for everyone.",
          "This supersedes the version circulated earlier in the week.",
          "Action items are listed at the end of this message.",
          "Flagging this for the next steering meeting.",
          "The draft is ready for a second pair of eyes.",
          "Costs came in slightly under the original estimate.",
          "We agreed to revisit this after the pilot wraps up.",
          "Sharing for visibility; no action needed unless you spot an issue." };

    public static List<MigrationItem> Generate(int count = DefaultItemCount)
    {
        var random = new Random(1234);
        var items = new List<MigrationItem>(count);
        for (var n = 1; n <= count; n++)
        {
            var created = BaseDate.AddMinutes(n * 37.0);
            var modified = created.AddMinutes(random.Next(0, 600));
            items.Add(new MigrationItem(
                Id: $"msg-{n:0000}",
                Subject: $"{SubjectTopics[random.Next(SubjectTopics.Length)]} #{n}",
                Sender: $"{FirstNames[random.Next(FirstNames.Length)]}.{LastNames[random.Next(LastNames.Length)]}@{Domains[random.Next(Domains.Length)]}".ToLowerInvariant(),
                Body: $"{BodyFragments[random.Next(BodyFragments.Length)]} {BodyFragments[random.Next(BodyFragments.Length)]}",
                CreatedUtc: created,
                ModifiedUtc: modified));
        }
        return items;
    }

    /// <summary>
    /// Deterministic "life happened in the source" operation: edits the body
    /// of 3 existing items and appends 2 new ones, every change stamped after
    /// the seeded window. A following delta sync must move exactly 5 items.
    /// </summary>
    public static List<MigrationItem> Mutate(IReadOnlyList<MigrationItem> current)
    {
        var items = current.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        var stamp = MutationBase;

        foreach (var index in new[] { 10, 200, 499 })
        {
            var original = items[index];
            items[index] = original with
            {
                Body = original.Body + " Updated: figures revised after quarter close.",
                ModifiedUtc = stamp,
            };
            stamp = stamp.AddHours(1);
        }

        var nextNumber = items.Count + 1;
        for (var k = 0; k < 2; k++)
        {
            items.Add(new MigrationItem(
                Id: $"msg-{nextNumber + k:0000}",
                Subject: $"Late addition #{nextNumber + k}",
                Sender: "ava.sharma@northwind.example",
                Body: "This message arrived after the initial migration window.",
                CreatedUtc: stamp,
                ModifiedUtc: stamp));
            stamp = stamp.AddHours(1);
        }
        return items;
    }
}
