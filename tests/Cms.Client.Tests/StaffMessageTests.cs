using System.Text.Json;
using Cms.Shared;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>
/// Windows test 2026-11-30 (MEDIUM 1): a staff "message" never showed on the PC; the agent (LocalService, session 0) only logged it.
/// The agent hands it to the lock screen as a job in state.json (like the process jobs); the lock screen shows it once, as plain text
/// cut to a safe length, and answers "shown". The acknowledgement says "shown" or "lock_screen_unavailable".
/// </summary>
public sealed class StaffMessageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 22, 24, 0, TimeSpan.Zero);

    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void The_text_comes_from_the_payload_of_the_admin_ui()
    {
        Assert.Equal("Test 30 message from staff", StaffMessages.ParseText(Payload("{\"text\":\"  Test 30 message from staff \"}")));
        Assert.Equal("Підійдіть до каси", StaffMessages.ParseText(Payload("{\"Text\":\"Підійдіть до каси\"}")));
        Assert.Equal("plain", StaffMessages.ParseText(Payload("\"plain\"")));
        Assert.Equal("from text", StaffMessages.ParseText("{\"text\":\"from text\"}"));
        Assert.Equal("not json", StaffMessages.ParseText("not json"));
        foreach (var empty in new object?[] { null, "", "   ", Payload("{}"), Payload("{\"text\":\"\"}"), Payload("{\"text\":5}"), Payload("42"), Payload("[\"a\"]") })
            Assert.Null(StaffMessages.ParseText(empty));
    }

    [Fact]
    public void The_text_is_plain_text_without_control_characters_or_direction_overrides()
    {
        Assert.Equal("Line 1\nLine 2\nend", StaffMessages.Clean("Line 1\r\nLine 2\rend"));
        Assert.Equal("a b", StaffMessages.Clean("a\tb\0\u0007"));
        Assert.Equal("evil.exe", StaffMessages.Clean("evil‮.exe⁦⁩﻿"));
        Assert.Equal("a\n\nb", StaffMessages.Clean("\n\na   \n\n\n\n b \n\n")); // at most one empty line, no spaces at the ends
        Assert.Equal("x�y", StaffMessages.Clean("x\uD800y"));                // a lone half of a surrogate pair
        // Markup stays text: the lock screen puts it into TextBlock.Text, which never parses it
        const string markup = "<Bold>Hi</Bold> &amp; {Binding Secret} <script>alert(1)</script> _Access";
        Assert.Equal(markup, StaffMessages.Clean(markup));
        Assert.Null(StaffMessages.Clean(" ‮\r\n\t "));
    }

    [Fact]
    public void A_long_text_is_cut_to_a_safe_length_and_lines()
    {
        var cut = StaffMessages.Clean(new string('x', 5000))!;
        Assert.Equal(StaffMessages.MaxLength, cut.Length);
        Assert.EndsWith("…", cut);

        var emoji = StaffMessages.Clean(new string('a', StaffMessages.MaxLength - 2) + "😀😀")!; // never half of a pair
        Assert.True(emoji.Length <= StaffMessages.MaxLength);
        Assert.DoesNotContain(emoji, char.IsSurrogate);
        Assert.Equal(StaffMessages.MaxLength - 2 + 1, emoji.Length); // the "a"s and the ellipsis

        var lines = StaffMessages.Clean(string.Join("\n", Enumerable.Range(1, 30).Select(i => $"line {i}")))!;
        Assert.Equal(StaffMessages.MaxLines, lines.Split('\n').Length);
        Assert.EndsWith("line 8…", lines);
    }

    [Fact]
    public void The_lock_screen_takes_a_message_job_once_and_only_with_a_text()
    {
        var trigger = new ProcessJobTrigger();
        var message = new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Message, Text = "Hi", RequestedUtc = Now.AddSeconds(-1) };
        var empty = new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Message, Text = " ", RequestedUtc = Now };
        var old = new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Message, Text = "late", RequestedUtc = Now - ProcessJobTrigger.MaxAge - TimeSpan.FromSeconds(1) };
        Assert.Equal(new[] { message.Id }, trigger.Take(new[] { message, empty, old }, Now).Select(j => j.Id));
        Assert.Empty(trigger.Take(new[] { message }, Now.AddSeconds(2))); // the next read of state.json: once per message
    }

    [Fact]
    public void The_job_with_its_text_goes_through_state_json()
    {
        var agent = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }; // Worker.JsonOptions
        var job = new ProcessJob { Id = Guid.NewGuid(), Kind = ProcessJobKinds.Message, Text = "Підійдіть до каси", RequestedUtc = Now };
        var json = JsonSerializer.Serialize(new[] { job }, agent);
        Assert.Contains("\"kind\":\"message\"", json);
        var read = JsonSerializer.Deserialize<ProcessJob[]>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Single();
        Assert.Equal((job.Id, ProcessJobKinds.Message, "Підійдіть до каси", Now), (read.Id, read.Kind, read.Text, read.RequestedUtc));
    }

    [Fact]
    public void The_acknowledgement_says_shown_or_why_not()
    {
        Assert.Equal(("done", StaffMessages.Shown), ProcessJobAnswers.Ack(ProcessJobKinds.Message, StaffMessages.Shown));
        Assert.Equal(("failed", RemoteProcessErrors.LockScreenUnavailable), ProcessJobAnswers.Ack(ProcessJobKinds.Message, null));
        Assert.Equal(("failed", StaffMessages.NotShown), ProcessJobAnswers.Ack(ProcessJobKinds.Message, RemoteProcesses.Error(StaffMessages.NotShown)));
        Assert.Equal(RemoteProcessErrors.Busy, ProcessJobAnswers.Failure(ProcessJobKinds.Message, RemoteProcessErrors.Busy));
        Assert.Equal(RemoteProcessErrors.BadRequest, ProcessJobAnswers.Failure(ProcessJobKinds.Message, RemoteProcessErrors.BadRequest));

        // The process jobs answer as before: JSON for the server (DeviceProcessesController)
        Assert.Equal(("failed", RemoteProcesses.Error(RemoteProcessErrors.LockScreenUnavailable)), ProcessJobAnswers.Ack(ProcessJobKinds.List, null));
        var kill = RemoteProcesses.Serialize(new KillResult(KillOutcomes.Killed, 5, "cs2"));
        Assert.Equal(("done", kill), ProcessJobAnswers.Ack(ProcessJobKinds.Kill, kill));
        Assert.Equal(("failed", RemoteProcesses.Error(RemoteProcessErrors.BadAnswer)), ProcessJobAnswers.Ack(ProcessJobKinds.Kill, RemoteProcesses.Error(RemoteProcessErrors.BadAnswer)));
        Assert.Equal(RemoteProcesses.Error(RemoteProcessErrors.Busy), ProcessJobAnswers.Failure(ProcessJobKinds.Kill, RemoteProcessErrors.Busy));
    }

    [Fact]
    public void Only_an_answer_that_fits_the_job_completes_it()
    {
        var list = RemoteProcesses.Serialize(new RemoteProcessList(Now, 1, 0, false, Array.Empty<RemoteProcess>()));
        var kill = RemoteProcesses.Serialize(new KillResult(KillOutcomes.Killed, 5, "cs2"));
        var error = RemoteProcesses.Error(RemoteProcessErrors.BadAnswer);
        Assert.True(ProcessJobAnswers.Fits(ProcessJobKinds.Message, StaffMessages.Shown));
        Assert.True(ProcessJobAnswers.Fits(ProcessJobKinds.Message, error));
        Assert.False(ProcessJobAnswers.Fits(ProcessJobKinds.Message, list));
        Assert.False(ProcessJobAnswers.Fits(ProcessJobKinds.Message, null));
        Assert.True(ProcessJobAnswers.Fits(ProcessJobKinds.List, list));
        Assert.False(ProcessJobAnswers.Fits(ProcessJobKinds.List, StaffMessages.Shown));
        Assert.True(ProcessJobAnswers.Fits(ProcessJobKinds.Kill, kill));
        Assert.False(ProcessJobAnswers.Fits(ProcessJobKinds.Kill, list));
        Assert.True(ProcessJobAnswers.Fits(ProcessJobKinds.Kill, error));
    }
}
