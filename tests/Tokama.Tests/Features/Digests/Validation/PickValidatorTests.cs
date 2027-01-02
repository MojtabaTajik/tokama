using System.Text.Json;
using System.Text.Json.Nodes;
using Tokama.Features.Digests.Validation;
using Tokama.Shared.Ai.Answers;
using Tokama.Shared.Interests;

namespace Tokama.Tests.Features.Digests.Validation;

public sealed class PickValidatorTests
{
    private const string _long = "Researchers sent nearly two million prompts with canary tokens to AI providers and watched where they surfaced.";
    private const string _ev = "nearly two million prompts with canary tokens";
    private const string _z = "CISA added an Azure Functions flaw to its catalog. Attackers exploited it to protect nothing, data.";
    private const string _reason = "A rare production postmortem with real numbers.";
    private const string _vulnTopic = "Actively exploited vulnerabilities that affect .BEAM or Erlang";

    private const string _rulesMd =
        "# My reading interests\n"
        + "- [high] Urban beekeeping: hive health, swarm control.\n"
        + "- [med] Timber framing: joints and loads.\n"
        + "- [low] News about .BEAM, Nomad and Oracle Forms.\n";

    private const string _stackMd = _rulesMd
        + "- Production stack: .BEAM/F#, Nomad.\n- [high] Actively exploited vulnerabilities that affect .BEAM or Erlang.\n";

    private const string _stackVulnMd =
        "- Production stack: .BEAM/F#, Nomad, Oracle Forms and Zabbix.\n"
        + "- [high] Actively exploited vulnerabilities (public list) and serious issues that affect .BEAM, Erlang or our dependencies.\n";

    private static readonly string[] _tabs = ["other", "garden", "workshop", "other", "garden"];

    private static Dictionary<string, WindowItem> Items(params (string Id, string Title, string Summary)[] items) =>
        items.ToDictionary(i => i.Id, i => new WindowItem(i.Title, i.Summary), StringComparer.Ordinal);

    private static Dictionary<string, WindowItem> BaseItems() => Items(
        ("a1", "<img src=x onerror=\"alert(1)\">Big news", _long),
        ("b2", "Second item", _long),
        ("c3", "Third item", "short"),
        ("d4", "Fourth item", _long + " .BEAM"),
        ("z", "T", _z),
        ("x", "CISA adds Exchange flaw",
            "CISA added a Microsoft Exchange Server XSS flaw to the catalog after evidence of active exploitation."),
        ("y", "CISA adds Nomad flaw",
            "CISA added a Nomad scheduler flaw to the catalog after evidence of active exploitation in the wild."),
        ("e", "Exchange flaw",
            "Microsoft Exchange exploited; IOC hosts include evil-c2.beam and several other attacker-controlled servers worldwide."));

    private static Dictionary<string, WindowItem> Copies(string summary, params string[] ids) =>
        ids.ToDictionary(i => i, _ => new WindowItem("t", summary), StringComparer.Ordinal);

    private static JsonObject Pick(string id, string? rule = "Urban beekeeping", params string[] evidence)
    {
        var pick = new JsonObject { ["id"] = id };
        if (rule is not null)
        {
            pick["rule"] = rule;
        }

        pick["evidence"] = new JsonArray(evidence.Select(q => (JsonNode?)JsonValue.Create(q)).ToArray());
        return pick;
    }

    private static JsonObject Good(string id) => Pick(id, "Urban beekeeping", _ev);

    private static JsonObject Exc(string id, params string[] evidence)
    {
        var pick = Pick(id, "exceptional", evidence);
        pick["exceptional_reason"] = _reason;
        return pick;
    }

    private static JsonDocument Doc(params JsonNode?[] picks) =>
        JsonDocument.Parse(new JsonObject { ["picks"] = new JsonArray(picks) }.ToJsonString());

    private static ValidationResult Run(
        JsonDocument doc, Dictionary<string, WindowItem>? items = null, string interests = _stackMd)
    {
        using (doc)
        {
            return PickValidator.Validate(doc, items ?? BaseItems(), InterestsParser.Parse(interests));
        }
    }

    private static string[] Ids(ValidationResult r) => r.Picks.Select(p => p.Id).ToArray();

    private static string[] Rej(ValidationResult r) => r.Rejections.Select(x => $"{x.Index}:{x.ItemId}:{x.Kind}").ToArray();

    private static string[] Warn(ValidationResult r) => r.Warnings.Select(x => $"{x.Index}:{x.Kind}").ToArray();

    private static ValidationResult RunOne(JsonObject pick, string interests = _rulesMd) => Run(Doc(pick), interests: interests);

    [Fact]
    public void Unknown_duplicate_and_malformed_ids_are_skipped_with_a_warning()
    {
        var r = Run(Doc(new JsonObject { ["id"] = "nope" }, Good("b2"), Good("b2"), new JsonObject { ["id"] = 5 }, "junk"));

        Assert.Equal(["b2"], Ids(r));
        Assert.Equal(["0:unknown_id", "2:duplicate_id", "3:bad_id", "4:bad_id"], Warn(r));
        Assert.Empty(r.Rejections);
    }

    [Fact]
    public void Picks_that_break_a_rule_are_rejected_and_the_good_one_is_kept()
    {
        var r = Run(Doc(
            Good("b2"),
            Pick("d4", "My swarm notes", "nearly two million prompts with canary"),
            Pick("c3", "Urban beekeeping", "short short short short"),
            Pick("a1", "Urban beekeeping", "this quote is not in the source")));

        Assert.Equal(["b2"], Ids(r));
        Assert.Equal("Urban beekeeping", r.Picks[0].Rule);
        Assert.Equal("high", r.Picks[0].Weight);
        Assert.Equal(["1:d4:unknown_rule", "2:c3:too_little_text", "3:a1:quote_not_found"], Rej(r));
        Assert.Equal("rule 'My swarm notes' is not a topic in your interests", r.Rejections[0].Message);
    }

    [Fact]
    public void A_low_pick_needs_a_reason_and_an_exceptional_pick_with_one_is_accepted()
    {
        var r = Run(Doc(Pick("d4", "News about .BEAM, Nomad and Oracle Forms", _ev), Exc("b2", _ev)));

        Assert.Equal(["b2"], Ids(r));
        Assert.Equal(("exceptional", "exceptional", "other"), (r.Picks[0].Weight, r.Picks[0].Rule, r.Picks[0].Tab));
        Assert.Equal(["0:d4:needs_reason"], Rej(r));
        Assert.Equal("a low pick needs an exceptional_reason", r.Rejections[0].Message);
    }

    [Fact]
    public void An_unknown_rule_is_rejected_even_with_a_short_quote()
    {
        var r = Run(Doc(Pick("b2", "Nope", "a b c d")));

        Assert.Empty(r.Picks);
        Assert.Equal(["0:b2:unknown_rule"], Rej(r));
    }

    private const string _linesMd =
        "- [high] Software supply chain: malicious packages and stolen signing keys\n"
        + "- [high] Outages and natural disasters, above all those that take down cloud regions or data centres\n"
        + "- [med] Business of technology companies: layoffs, acquisitions, fines and court rulings\n"
        + "- [med] Databases, the relational ones\n"
        + "- [med] Databases, the other ones\n";

    // The wording of recorded answers: the whole line for a name before a colon, and the start of a name before a comma.
    [Theory]
    [InlineData("Software supply chain: malicious packages and stolen signing keys", "Software supply chain")]
    [InlineData("Business of technology companies: layoffs, acquisitions, fines and court rulings", "Business of technology companies")]
    [InlineData("Outages and natural disasters", "Outages and natural disasters, above all those that take down cloud regions or data centres")]
    [InlineData("software supply chain.", "Software supply chain")]
    [InlineData("Outages and natural", null)] // not up to a comma
    [InlineData("Software supply chain of chips", null)]
    [InlineData("Databases", null)] // fits two
    [InlineData(": malicious packages", null)]
    [InlineData("", null)]
    public void A_rule_written_longer_or_shorter_counts_when_it_fits_exactly_one_topic(string written, string? topic)
    {
        var r = RunOne(Pick("b2", written, _ev), _linesMd);

        Assert.Equal(topic is null ? [] : [topic], r.Picks.Select(p => p.Rule));
        Assert.Equal(topic is null ? 1 : 0, r.Rejections.Count(x => x.Kind == RejectionKinds.UnknownRule));
    }

    // "kernel" and "Ingress" are part of a stack of Linux and Kubernetes, and no word says so: two such picks pass.
    [Fact]
    public void Two_vulnerability_picks_that_name_nothing_from_the_stack_pass_under_their_own_topic()
    {
        const string md = "## Security\n- [high] Exploited vulnerabilities and serious flaws in Kubernetes or Linux\n"
            + "Production stack: Kubernetes, Linux.\n";
        const string rule = "Exploited vulnerabilities and serious flaws in Kubernetes or Linux";
        var items = Items(
            ("i1", "2.4.7 fix for identity header bypass was incomplete", _long),
            ("i2", "Local root through the ring-buffer file system", _long + " Affects kernels from 6.8."),
            ("i3", "Memory exhaustion in the rate limiter", _long),
            ("i4", "A root bug on Linux", _long));

        var r = Run(Doc(Pick("i1", rule, _ev), Pick("i2", rule, _ev), Pick("i3", rule, _ev), Pick("i4", rule, _ev)), items, md);

        Assert.Equal(["i1", "i2", "i4"], Ids(r));
        Assert.All(r.Picks, p => Assert.Equal((rule, "security"), (p.Rule, p.Tab)));
        Assert.Equal(["2:i3:no_stack_match"], Rej(r));
    }

    // Recorded: a kernel flaw that never says "Linux", in one story with a report that does, listed after two picks
    // that took both places. Only a group that counts for the merge can speak for it.
    [Theory]
    [InlineData("i3 i4", true)]
    [InlineData("", false)]
    [InlineData("i3 i4;i4 i5", false)] // an item in two groups
    [InlineData("i1 i2 i3 i4", false)] // more than 3 picks
    public void Another_article_of_a_picks_story_can_name_the_stack(string groups, bool accepted)
    {
        const string md = "- [high] Exploited vulnerabilities in Linux\nProduction stack: Linux.\n";
        const string rule = "Exploited vulnerabilities in Linux";
        var items = Items(
            ("i1", "A flaw in a mail server", _long), ("i2", "A flaw in a chat server", _long),
            ("i3", "Local root through the ring-buffer file system", _long), ("i4", "New Linux root bug", _long),
            ("i5", "Another report", _long));
        var answer = new JsonObject
        {
            ["stories"] = new JsonArray([.. groups.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(g => (JsonNode?)Story("One", g.Split(' ')))]),
            ["picks"] = groups == "i1 i2 i3 i4"
                ? new JsonArray(Pick("i1", rule, _ev), Pick("i2", rule, _ev), Pick("i3", rule, _ev), Pick("i4", rule, _ev))
                : new JsonArray(Pick("i1", rule, _ev), Pick("i2", rule, _ev), Pick("i3", rule, _ev)),
        };

        var r = Run(JsonDocument.Parse(answer.ToJsonString()), items, md);

        Assert.Equal(accepted, Ids(r).Contains("i3"));
    }

    // "x" and "y" are Exchange flaws, outside the stack; "z" is the model's own exceptional pick.
    [Theory]
    [InlineData(new[] { "x", "y", "z" }, "2:z:too_many_exceptional")]
    [InlineData(new[] { "z", "x", "y" }, "2:y:no_stack_match")]
    public void Picks_outside_the_stack_and_exceptional_picks_share_two_places_in_the_order_of_the_answer(
        string[] order, string refused)
    {
        const string rule = "Actively exploited vulnerabilities (public list) and serious issues that affect .BEAM, Erlang or our dependencies";
        const string flaw = "CISA added a Microsoft Exchange Server XSS flaw to the catalog after evidence of active exploitation.";
        var items = Items(("x", "CISA adds Exchange flaw", flaw), ("y", "CISA adds Exchange flaw", flaw), ("z", "T", _z));

        var r = Run(
            Doc([.. order.Select(id => id == "z"
                ? Exc("z", "CISA added an Azure Functions")
                : Pick(id, rule, "added a Microsoft Exchange Server"))]),
            items, _stackVulnMd);

        Assert.Equal(order.Take(2), Ids(r));
        Assert.Equal([refused], Rej(r));
    }

    [Theory]
    [InlineData("CISA added an Azure Functions")]
    [InlineData("to protect nothing, data")]
    [InlineData("... CISA added an Azure")]
    public void A_quote_found_word_for_word_is_accepted(string quote)
    {
        var r = RunOne(Pick("z", "Urban beekeeping", quote));

        Assert.Equal(["z"], Ids(r));
        Assert.Empty(r.Rejections);
    }

    [Theory]
    [InlineData("about agents CISA added")]
    [InlineData("SA added an Az")]
    public void A_quote_not_found_in_one_field_is_rejected(string quote) =>
        Assert.Equal(["0:z:quote_not_found"], Rej(RunOne(Pick("z", "Urban beekeeping", quote))));

    [Fact]
    public void The_message_for_a_missing_quote_shows_at_most_60_characters_of_it()
    {
        var quote = string.Join(' ', Enumerable.Repeat("missing", 20));
        var r = RunOne(Pick("z", "Urban beekeeping", quote));

        Assert.Equal("evidence quote not found in the title or summary: '" + quote[..60] + "'", r.Rejections[0].Message);
    }

    [Fact]
    public void Evidence_must_be_a_list_of_one_to_three_quotes()
    {
        var q = "CISA added an Azure Functions";
        var none = Pick("z", "Urban beekeeping", q);
        none.Remove("evidence");
        var text = Pick("z", "Urban beekeeping");
        text["evidence"] = q;

        foreach (var pick in new[] { Pick("z", "Urban beekeeping", q, q, q, q), Pick("z", "Urban beekeeping"), none, text })
        {
            Assert.Equal(["0:z:evidence_count"], Rej(RunOne(pick)));
        }
    }

    [Theory]
    [InlineData(". . . .")]
    [InlineData("... ... ... to")]
    [InlineData("( an Azure )")]
    [InlineData("* * * *")]
    [InlineData("- - - -")]
    [InlineData("| | | |")]
    [InlineData("• • • •")]
    [InlineData("_ _ _ _")]
    [InlineData("| Name | Value")]
    [InlineData("1 2 3 4")]
    [InlineData("2024 2025 10 5")]
    [InlineData("Ⅻ ① １ ½")]
    [InlineData("١ ٢ ٣ ٤")]
    [InlineData("CISA added Azure")]
    public void A_quote_needs_four_words_after_its_edge_punctuation_is_trimmed(string quote) =>
        Assert.Equal(["0:z:short_quote"], Rej(RunOne(Pick("z", "Urban beekeeping", quote))));

    [Fact]
    public void A_quote_that_is_not_text_or_a_short_first_quote_is_a_short_quote()
    {
        var number = Pick("z", "Urban beekeeping");
        ((JsonArray)number["evidence"]!).Add(5);

        Assert.Equal(["0:z:short_quote"], Rej(RunOne(number)));
        Assert.Equal(["0:z:short_quote"], Rej(RunOne(Pick("z", "Urban beekeeping", "x", "made up quote here"))));
    }

    [Fact]
    public void Each_quote_is_checked_fully_before_the_next_one() =>
        Assert.Equal(["0:z:quote_not_found"], Rej(RunOne(Pick("z", "Urban beekeeping", "made up quote here", "x"))));

    [Theory]
    [InlineData("urban beekeeping")]
    [InlineData("Urban  beekeeping.")]
    [InlineData("Urban beekeeping. ")]
    public void A_rule_matches_a_topic_ignoring_case_spacing_and_a_trailing_period(string rule)
    {
        var r = RunOne(Pick("z", rule, "CISA added an Azure Functions"));

        Assert.Equal(["z"], Ids(r));
        Assert.Equal(("Urban beekeeping", "high"), (r.Picks[0].Rule, r.Picks[0].Weight));
    }

    [Fact]
    public void The_exceptional_rule_is_case_sensitive()
    {
        var pick = Pick("z", "Exceptional", "CISA added an Azure");
        pick["exceptional_reason"] = _reason;

        Assert.Equal(["0:z:unknown_rule"], Rej(RunOne(pick)));
    }

    [Fact]
    public void At_most_two_exceptional_picks_are_accepted()
    {
        var r = Run(Doc(Exc("x0", "CISA added an Azure"), Exc("x1", "CISA added an Azure"), Exc("x2", "CISA added an Azure")),
            Copies(_z, "x0", "x1", "x2"));

        Assert.Equal(["x0", "x1"], Ids(r));
        Assert.Equal(["2:x2:too_many_exceptional"], Rej(r));
        Assert.Equal("more than 2 picks that are exceptional or name nothing from your stack", r.Rejections[0].Message);
    }

    [Fact]
    public void A_rejected_exceptional_pick_does_not_use_up_the_quota()
    {
        var r = Run(
            Doc(Exc("x0", "not in the source at all"), Exc("x1", "CISA added an Azure"), Exc("x2", "CISA added an Azure"),
                Exc("x3", "CISA added an Azure")),
            Copies(_z, "x0", "x1", "x2", "x3"));

        Assert.Equal(["x1", "x2"], Ids(r));
        Assert.Equal(["0:x0:quote_not_found", "3:x3:too_many_exceptional"], Rej(r));
    }

    [Theory]
    [InlineData("too short")]
    [InlineData("   nineteen chars here  ")]
    [InlineData("\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B\u200B")]
    public void A_short_or_empty_reason_is_not_a_reason(string reason)
    {
        var pick = Pick("d4", "News about .BEAM, Nomad and Oracle Forms", _ev);
        pick["exceptional_reason"] = reason;

        Assert.Equal(["0:d4:needs_reason"], Rej(Run(Doc(pick))));
    }

    [Fact]
    public void A_reason_that_is_not_text_is_not_a_reason()
    {
        var pick = Pick("d4", "News about .BEAM, Nomad and Oracle Forms", _ev);
        pick["exceptional_reason"] = 5;

        Assert.Equal(["0:d4:needs_reason"], Rej(Run(Doc(pick))));
    }

    [Fact]
    public void A_reason_of_exactly_twenty_characters_is_enough_and_a_long_one_is_cut()
    {
        var ok = Pick("d4", "News about .BEAM, Nomad and Oracle Forms", _ev);
        ok["exceptional_reason"] = new string('r', 20);
        var cut = Pick("b2", "News about .BEAM, Nomad and Oracle Forms", _ev);
        cut["exceptional_reason"] = new string('r', 500);
        var r = Run(Doc(ok, cut));

        Assert.Equal(["d4", "b2"], Ids(r));
        Assert.Equal(new string('r', 20), r.Picks[0].ExceptionalReason);
        Assert.Equal(200, r.Picks[1].ExceptionalReason!.Length);
        Assert.EndsWith("…", r.Picks[1].ExceptionalReason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_blank_reason_on_a_high_pick_is_stored_as_nothing()
    {
        var pick = Good("b2");
        pick["exceptional_reason"] = "  ";

        Assert.Null(Run(Doc(pick)).Picks[0].ExceptionalReason);
    }

    [Fact]
    public void Too_little_source_text_is_checked_first_even_for_an_exceptional_pick()
    {
        var r = Run(Doc(new JsonObject { ["id"] = "c3", ["rule"] = "exceptional" }));

        Assert.Equal(["0:c3:too_little_text"], Rej(r));
    }

    [Fact]
    public void The_source_needs_eighty_characters_after_trimming()
    {
        var items = Items(("s79", "t", "alpha beta gamma delta " + new string('x', 56)), ("s80", "t", "alpha beta gamma delta " + new string('x', 57)));
        var r = Run(Doc(Pick("s79", "Urban beekeeping", "alpha beta gamma delta"), Pick("s80", "Urban beekeeping", "alpha beta gamma delta")), items);

        Assert.Equal(["s80"], Ids(r));
        Assert.Equal(["0:s79:too_little_text"], Rej(r));
    }

    [Fact]
    public void A_rejected_id_can_be_accepted_when_the_model_sends_it_again()
    {
        var r = Run(Doc(Pick("b2", "Urban beekeeping", "not in the source at all"), Good("b2")));

        Assert.Equal(["b2"], Ids(r));
        Assert.Equal(["0:b2:quote_not_found"], Rej(r));
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Only_twenty_picks_are_accepted_and_long_text_is_cut()
    {
        var ids = Enumerable.Range(0, 25).Select(i => $"i{i}").ToArray();
        var picks = ids.Select(id =>
        {
            var p = Good(id);
            p["why"] = new string('w', 500);
            p["summary"] = string.Concat(Enumerable.Repeat("word ", 200));
            return (JsonNode?)p;
        }).ToArray();
        var r = Run(Doc(picks), Copies(_long, ids));

        Assert.Equal(ids.Take(20), Ids(r));
        Assert.Equal(Enumerable.Range(1, 20), r.Picks.Select(p => p.Rank));
        Assert.Equal(["20:too_many_picks"], Warn(r));
        Assert.Equal(200, r.Picks[0].Why.Length);
        Assert.EndsWith("…", r.Picks[0].Why, StringComparison.Ordinal);
        Assert.Equal(395, r.Picks[0].Summary.Length);
    }

    [Fact]
    public void Picks_after_the_twentieth_are_not_judged()
    {
        var ids = Enumerable.Range(0, 21).Select(i => $"i{i}").ToArray();
        var picks = ids.Take(20).Select(id => (JsonNode?)Good(id)).Append(Pick("i20", "Not a topic", _ev)).ToArray();
        var r = Run(Doc(picks), Copies(_long, ids));

        Assert.Equal(20, r.Picks.Count);
        Assert.Equal(["20:too_many_picks"], Warn(r));
        Assert.Empty(r.Rejections);
    }

    [Fact]
    public void Rejected_picks_do_not_count_towards_the_twenty()
    {
        var ids = Enumerable.Range(0, 23).Select(i => $"i{i}").ToArray();
        var picks = ids.Select(id => (JsonNode?)(id is "i0" or "i1" or "i2" ? Pick(id, "Not a topic", _ev) : Good(id))).ToArray();
        var r = Run(Doc(picks), Copies(_long, ids));

        Assert.Equal(ids.Skip(3), Ids(r));
        Assert.Equal(3, r.Rejections.Count);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Urgent_and_update_are_true_only_for_the_JSON_value_true()
    {
        var yes = Good("a1");
        yes["update"] = true;
        yes["urgent"] = true;
        var no = Good("b2");
        no["update"] = "yes";
        no["urgent"] = 1;
        var r = Run(Doc(yes, no));

        Assert.Equal([(true, true), (false, false)], r.Picks.Select(p => (p.Urgent, p.Update)));
    }

    [Fact]
    public void The_tab_comes_from_the_topics_heading_and_the_models_tab_is_ignored()
    {
        const string md = "- [high] Ungrouped topic: x\n# Garden\n- [high] Soil tests: lime\n# Workshop\n- [med] Tool sharpening: stones\n";
        const string quote = "CISA added an Azure Functions";
        var items = Copies(_z, "x0", "x1", "x2", "x3", "x4");
        var x4 = Pick("x4", "Soil tests", quote);
        x4["tab"] = "workshop";
        var r = Run(
            Doc(Pick("x0", "Ungrouped topic", quote), Pick("x1", "Soil tests", quote), Pick("x2", "Tool sharpening", quote),
                Exc("x3", quote), x4),
            items, md);

        Assert.Equal(_tabs, r.Picks.Select(p => p.Tab));
        Assert.Empty(r.Rejections);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Without_topics_only_exceptional_picks_can_be_accepted()
    {
        var r = Run(Doc(Good("b2"), Exc("z", "CISA added an Azure Functions")), interests: "");

        Assert.Equal(["z"], Ids(r));
        Assert.Equal(["0:b2:unknown_rule"], Rej(r));
    }

    [Fact]
    public void Lone_surrogates_in_the_answer_never_make_the_validator_throw()
    {
        const string json = """
            {"headline":"\ud800","scores":{"\ud800":3},"picks":[{"id":"\ud800"},
            {"id":"b2","rule":"\ud800","evidence":["nearly two million prompts with canary tokens"]},
            {"id":"a1","rule":"Urban beekeeping","evidence":["\ud800 a b c"]}],
            "stories":[{"event":"\ud800","ids":["\ud800","a1"]}]}
            """;
        var r = Run(JsonDocument.Parse(json));

        Assert.Empty(r.Picks);
        Assert.Equal(["0:bad_id"], Warn(r));
        Assert.Equal(["1:b2:unknown_rule", "2:a1:short_quote"], Rej(r));
        Assert.Equal("rule (missing) is not a topic in your interests", r.Rejections[0].Message);
        Assert.Equal("", r.Headline);
        Assert.Empty(r.Scores);
    }

    [Fact]
    public void A_root_without_a_picks_array_is_a_bad_answer()
    {
        using var doc = JsonDocument.Parse("{\"picks\":3}");

        var ex = Assert.Throws<BadModelAnswerException>(() =>
            PickValidator.Validate(doc, BaseItems(), InterestsParser.Parse(_stackMd)));
        Assert.Equal(BadModelAnswerException.FixedMessage, ex.Message);
    }

    [Theory]
    [InlineData("{\"a1\":5,\"b2\":1,\"c3\":6,\"d4\":0,\"zz\":3,\"a1 \":2,\"x\":\"4\",\"y\":true,\"q\":3.0}", "a1=5,b2=1")]
    [InlineData("{\"b2\":4.0,\"d4\":true,\"c3\":null}", "")]
    [InlineData("null", "")]
    [InlineData("[]", "")]
    [InlineData("\"3\"", "")]
    [InlineData("[1,2]", "")]
    [InlineData("\"none\"", "")]
    [InlineData("{\"a1\":9,\"b2\":\"high\"}", "")]
    [InlineData("{\"a1\":5,\"a1\":9}", "")]
    [InlineData("{\"a1\":9,\"a1\":5}", "a1=5")]
    public void Scores_keep_only_whole_numbers_from_1_to_5_for_known_items(string scores, string expected)
    {
        var r = Run(JsonDocument.Parse("{\"picks\":[],\"scores\":" + scores + "}"));

        Assert.Equal(expected, string.Join(',', r.Scores.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}")));
        Assert.Empty(r.Rejections);
    }

    [Fact]
    public void Missing_scores_give_none()
    {
        Assert.Empty(Run(Doc()).Scores);
    }

    private static JsonObject Story(string? happened, params string[] ids) =>
        new() { ["event"] = happened, ["ids"] = new JsonArray(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) };

    private static string[][] Stories(params JsonNode?[] stories) =>
    [
        .. Run(new JsonObject { ["stories"] = new JsonArray(stories), ["picks"] = new JsonArray() }.ToJsonString(), Copies(_long, "a", "b", "c", "d", "e", "f", "g", "h", "i"))
            .Stories.Select(s => s.ToArray()),
    ];

    [Fact]
    public void A_story_keeps_its_known_items_once_and_needs_two_of_them_and_a_name()
    {
        var stories = Stories(
            Story("A release", "b", "a", "b", "zz"),
            Story("Only one known", "c", "zz"),
            Story("Only one, twice", "d", "d"),
            Story(null, "e", "f"),
            Story(" ", "g", "h"),
            new JsonObject { ["event"] = "No ids" },
            new JsonObject { ["event"] = "Not a list", ["ids"] = "a" },
            7,
            null);

        Assert.Equal([["b", "a"]], stories);
    }

    // A contradiction says that the model was unsure: neither group counts, also not for the items named once.
    [Fact]
    public void Groups_that_share_an_item_are_ignored()
    {
        var stories = Stories(
            Story("One", "a", "b"), Story("Two", "b", "c"), Story("Three", "d", "e"),
            Story("Four", "f", "g"), Story(null, "g"));

        Assert.Equal([["d", "e"]], stories);
    }

    // A model that puts everything into one group must not leave one pick.
    [Theory]
    [InlineData(20, 1)]
    [InlineData(21, 0)]
    public void A_group_of_more_than_20_items_is_ignored(int size, int stories)
    {
        var ids = Enumerable.Range(1, size).Select(i => $"i{i}").ToArray();

        var read = Run(new JsonObject { ["stories"] = new JsonArray(Story("One", ids)), ["picks"] = new JsonArray() }.ToJsonString(), Copies(_long, ids));

        Assert.Equal(stories, read.Stories.Count);
    }

    // The prompt allows one pick of a group. A refused pick is not lost by the merge and does not count.
    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    public void A_group_with_more_than_3_picks_is_ignored(int picks, int stories)
    {
        var ids = Enumerable.Range(1, 6).Select(i => $"i{i}").ToArray();
        var answer = new JsonObject
        {
            ["stories"] = new JsonArray(Story("One", ids)),
            ["picks"] = new JsonArray([.. ids.Take(picks).Select(Good), Pick("i6", "Not a topic")]),
        };

        var read = Run(answer.ToJsonString(), Copies(_long, ids));

        Assert.Equal((picks, stories), (read.Picks.Count, read.Stories.Count));
    }

    [Theory]
    [InlineData("{\"picks\":[]}")]
    [InlineData("{\"picks\":[],\"stories\":{}}")]
    public void Without_a_list_of_stories_there_are_none(string json) => Assert.Empty(Run(json).Stories);

    [Fact]
    public void The_highest_pick_of_a_story_stays_with_the_others_as_its_sources()
    {
        var urgent = Good("c");
        urgent["urgent"] = true;
        var answer = new JsonObject
        {
            // "d" was not picked, and the last group has no pick at all.
            ["stories"] = new JsonArray(Story("One", "c", "d", "a"), Story("Two", "f", "g")),
            ["picks"] = new JsonArray(Good("a"), Good("b"), urgent, Good("e")),
        };

        var merged = StoryMerge.Apply(Run(answer.ToJsonString(), Copies(_long, "a", "b", "c", "d", "e", "f", "g")));

        Assert.Equal(["a", "b", "e"], merged.Picks.Select(p => p.Id));
        Assert.Equal([1, 2, 3], merged.Picks.Select(p => p.Rank));
        Assert.Equal([true, false, false], merged.Picks.Select(p => p.Urgent));
        Assert.Equal([["c", "d"], [], []], merged.Picks.Select(p => p.AlsoCovered.ToArray()));
    }

    [Fact]
    public void Text_fields_are_cleaned_and_cut()
    {
        var pick = Pick("b2", "Urban beekeeping", "nearly  two million\tprompts with canary tokens");
        pick["exceptional_reason"] = "A reason\u0007 with a control character in it";
        var items = Items(("b2", "t", _long), ("w", "t", string.Concat(Enumerable.Repeat("word ", 100))));
        var r = Run(Doc(pick, Pick("w", "Urban beekeeping", string.Join(' ', Enumerable.Repeat("word", 80)))), items);
        var headline = Run(new JsonObject { ["picks"] = new JsonArray(), ["headline"] = new string('h', 999) }.ToJsonString());

        Assert.Equal(["nearly two million prompts with canary tokens"], r.Picks[0].Evidence);
        Assert.Equal("A reason with a control character in it", r.Picks[0].ExceptionalReason);
        Assert.True(r.Picks[1].Evidence[0].Length <= 300);
        Assert.EndsWith("…", r.Picks[1].Evidence[0], StringComparison.Ordinal);
        Assert.Equal(200, headline.Headline.Length);
    }

    [Theory]
    [InlineData("{\"picks\":[]}")]
    [InlineData("{\"picks\":[],\"headline\":5}")]
    public void A_missing_or_non_text_headline_is_empty(string json) =>
        Assert.Equal("", Run(json).Headline);

    private static ValidationResult Run(string json) => Run(JsonDocument.Parse(json));

    private static ValidationResult Run(string json, Dictionary<string, WindowItem> items) => Run(JsonDocument.Parse(json), items);

    [Fact]
    public void Rejection_lines_name_the_pick_and_the_problem()
    {
        const string md = "# Me\n\n- [high] Soil tests: lime and datasets.\n";
        const string summary = "We built an evaluation harness for agents and measured how often judges disagree with humans across many runs.";
        const string quote = "how often judges disagree with humans";
        var items = Items(("101", "t", summary), ("102", "t", summary));
        var bad = Run(Doc(Pick("101", "Not a topic", quote)), items, md);
        var mixed = Run(Doc(Pick("101", "Soil tests", quote), Pick("102", "Not a topic", quote)), items, md);
        var good = Run(Doc(Pick("101", "Soil tests", quote)), items, md);

        Assert.Equal(["pick 0 (101) REJECTED: rule 'Not a topic' is not a topic in your interests"], RejectionText.For(bad));
        Assert.Equal(["101"], Ids(mixed));
        Assert.Equal(["pick 1 (102) REJECTED: rule 'Not a topic' is not a topic in your interests"], RejectionText.For(mixed));
        Assert.Empty(RejectionText.For(good));
    }

    [Fact]
    public void A_rejection_line_is_one_line_of_at_most_300_characters()
    {
        var rule = new string('r', 200) + "\n" + new string('s', 200);
        var r = Run(Doc(Pick("b2", rule, _ev)));

        var line = Assert.Single(RejectionText.For(r));
        Assert.DoesNotContain('\n', line);
        Assert.Equal(300, line.Length);
    }
}
