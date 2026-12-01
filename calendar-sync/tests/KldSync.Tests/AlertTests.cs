using KldSync.Core.Ipc;

namespace KldSync.Tests;

public class AlertTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Reminder = TimeSpan.FromHours(4);

    [Fact]
    public void Healthy_Hides() =>
        Assert.Equal(AlertAction.Hide, AlertPolicy.Decide(null, null, default, Now, Reminder));

    [Fact]
    public void Problem_Shows() =>
        Assert.Equal(AlertAction.Show, AlertPolicy.Decide(ProblemCodes.GoogleAuth, null, default, Now, Reminder));

    [Fact]
    public void Dismissed_SameProblem_StaysHidden_UntilReminder()
    {
        Assert.Equal(AlertAction.Hide, AlertPolicy.Decide(ProblemCodes.GoogleAuth, ProblemCodes.GoogleAuth, Now, Now.AddHours(3), Reminder));
        Assert.Equal(AlertAction.Show, AlertPolicy.Decide(ProblemCodes.GoogleAuth, ProblemCodes.GoogleAuth, Now, Now.AddHours(4), Reminder));
    }

    [Fact]
    public void Dismissed_DifferentProblem_Shows() =>
        Assert.Equal(AlertAction.Show, AlertPolicy.Decide(ProblemCodes.M365Unreachable, ProblemCodes.GoogleAuth, Now, Now.AddMinutes(1), Reminder));

    [Fact]
    public void ProblemFields_RoundTripOverPipeJson()
    {
        var msg = new PipeMessage
        {
            Type = MessageTypes.StatusChanged,
            Status = new ServiceStatus { ProblemCode = ProblemCodes.SyncFailed, ProblemText = "boom", ProblemSinceUtc = Now },
        };
        var back = PipeMessage.Parse(msg.Serialize())!;
        Assert.Equal(ProblemCodes.SyncFailed, back.Status!.ProblemCode);
        Assert.Equal("boom", back.Status.ProblemText);
        Assert.Equal(Now, back.Status.ProblemSinceUtc);
    }
}
