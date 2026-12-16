using CSweet.TaxEngine.Calculations;
using CSweet.TaxFiling.Contracts;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CSweet.TaxFiling.Cli;

// Local join for the 2025 operating LLC interview. No aliases, roster or
// supporting worksheets are added to the filing protocol.
internal static class CaliforniaMembers2025
{
    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException();
    }

    private static int Whole(string text)
    {
        if (text.Length > 9 || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new InvalidDataException();
        return value;
    }

    private static string Row(string text, string marker)
    {
        var row = text.Split('\n').Single(s => s.StartsWith(marker, StringComparison.Ordinal));
        Require(row.StartsWith(marker + "1 ", StringComparison.Ordinal) ||
            marker == "CA-E/" && row.StartsWith(marker + "2 ", StringComparison.Ordinal));
        return row[(marker.Length + 2)..];
    }

    private static string[] Column(string[] fields, string key, int count)
    {
        var matches = fields.Where(f => f.StartsWith(key + "=", StringComparison.Ordinal)).ToArray();
        Require(matches.Length == 1);
        var items = matches[0][(key.Length + 1)..].Split(',');
        Require(items.Length == count);
        return items;
    }

    private static int Amount(string line, string key) => Whole(line.Split(' ')
        .Single(f => f.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..]);

    private static string Name(string name)
    {
        Require(Regex.IsMatch(name, @"\A[a-z][a-z-]{0,19}\z"));
        return name;
    }

    internal static string[] Compare(string home, ReviewPacket packet,
        (string Text, string Member, string Recipient)[] businesses)
    {
        var fields = Row(home, "CA-ROWS/").Split('|');
        var owners = fields[1].Split(',');
        int count = owners.Length;
        Require(count == businesses.Length && Row(home, "CA-E/").Length != 0);
        // TaxPrep omits the column for an all-ordinary household. When
        // present, each member without a service payment has a literal 0.
        var services = fields.Any(f => f.StartsWith("services=", StringComparison.Ordinal))
            ? Column(fields, "services", count) : null;
        Require(services == null || services.Any(s => s != "0"));
        var annual = Column(fields, "annual", count);
        var earned = Column(fields, "earn", count);
        var gross = fields.Any(f => f.StartsWith("qbiGross=", StringComparison.Ordinal))
            ? Column(fields, "qbiGross", count) : null;
        // Older drafts and manual worksheets carry no member-order marker.
        // For a linked Statement A, validate the richer evidence before staging.
        if (fields.Any(f => f.StartsWith("qbiMembers=", StringComparison.Ordinal)))
            Require(gross == null && !fields.Any(f => f.StartsWith("qbiRent=", StringComparison.Ordinal)) &&
                Column(fields, "qbiMembers", count).SequenceEqual(owners));
        var aliases = new string[count];
        var seen = new HashSet<string>();
        string Form(string name) => packet.Federal.Single(row => row.StartsWith(name + " ", StringComparison.Ordinal));
        var schedule = Form("E");
        var qbi = Form("8995");
        Require(Amount(Form("1040"), "status") == 2 && Amount(packet.State!, "add") == annual.Sum(Whole));
        var ordinary = new int[count];
        var weights = new int[count];
        foreach (var (i, (text, member, recipient)) in businesses.Index())
        {
            const string prefix = "# 2025 form drafts · business 2025 ";
            Require(text.StartsWith(prefix, StringComparison.Ordinal) && recipient is "primary" or "spouse");
            string alias = aliases[i] = Name(text[prefix.Length..text.IndexOf('\n')]);
            Require(seen.Add(alias) && owners[i] == alias + ":" + recipient);
            var roster = Row(text, "CA-LLC/").Split('|');
            var names = roster[0].Split(',').Select(Name).ToArray();
            int index = Array.IndexOf(names, member);
            var k1s = text.Split('\n').Where(s => s.StartsWith("K1 ", StringComparison.Ordinal)).ToArray();
            Require(index >= 0 && names.Length == k1s.Length && names.Distinct().Count() == names.Length);
            string Detail(string key) => Column(roster, key, names.Length)[index];
            var se = Detail("se").Split(':');
            var statement = Detail("qbi").Split(':');
            var k1 = k1s[index];
            int income = ordinary[i] = Amount(k1, "1");
            int paid = Amount(k1, "4a");
            string split = paid == 0 ? "0" : FormattableString.Invariant($"{income}:{paid}");
            Require(income > 0 && Amount(k1, "4b") == 0 && Amount(k1, "4c") == paid &&
                (services?[i] ?? "0") == split &&
                se.Length == 2 && se[0] == earned[i] && Whole(earned[i]) == income + paid &&
                Whole(se[1]) >= Whole(earned[i]) && statement.Length == 3 && Whole(statement[0]) == income &&
                Detail("annual") == annual[i] && Amount(schedule, $"P{"ABCD"[i]}k") == income + paid);
            weights[i] = Whole(se[1]);
            if (gross != null) Require(gross[i] == owners[i] + ":" + se[1]);
        }
        var groups = Enumerable.Range(0, count).GroupBy(i => businesses[i].Recipient).ToArray();
        Require((groups.Length < count) == (gross != null) &&
            packet.Federal.Count(row => row.StartsWith("SE-", StringComparison.Ordinal)) == groups.Length &&
            Amount(schedule, "32") == earned.Sum(Whole));
        foreach (var group in groups)
        {
            var se = Form("SE-" + group.Key);
            Require(Amount(se, "2") == group.Sum(i => Whole(earned[i])));
            var shares = MemberDeduction.Allocate(Amount(se, "13"), group.Select(i => weights[i]).ToArray())
                ?? throw new InvalidDataException();
            foreach (var (position, i) in group.Index())
                Require(Amount(qbi, "B" + (i + 1).ToString(CultureInfo.InvariantCulture)) == ordinary[i] - shares[position]);
        }
        return aliases;
    }
}
