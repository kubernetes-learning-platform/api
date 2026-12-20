using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.V1;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

public static class SessionStatuses
{
    public static bool IsActive(SessionState state) =>
        state is SessionState.Queued or SessionState.Starting or SessionState.Live or SessionState.Reconnecting;

    public static SessionStatus From(SessionEntity session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var status = new SessionStatus
        {
            Phase = session.Status switch
            {
                SessionState.Queued => SessionPhase.Queued,
                SessionState.Starting => SessionPhase.Starting,
                SessionState.Live => SessionPhase.Live,
                SessionState.Reconnecting => SessionPhase.Reconnecting,
                SessionState.Ended => SessionPhase.Ended,
                SessionState.Failed => SessionPhase.Failed,
                _ => SessionPhase.Unspecified,
            },
        };
        if (session.Status == SessionState.Starting)
        {
            status.StartingStep = StartingStep.WaitingForSandbox;
        }

        if (session.StartedAt is { } startedAt)
        {
            status.StartedAt = Timestamp.FromDateTimeOffset(startedAt);
        }

        if (session.EndReason is { } reason)
        {
            status.EndReason = ToProto(reason);
        }

        return status;
    }

    public static SessionStatus From(SessionEntity session, uint? queuePosition)
    {
        var status = From(session);
        if (status.Phase != SessionPhase.Queued)
        {
            return status;
        }

        if (queuePosition is { } position)
        {
            status.QueuePosition = position;
            return status;
        }

        return Starting(StartingStep.WaitingForSandbox);
    }

    public static SessionStatus Queued(uint position) => new() { Phase = SessionPhase.Queued, QueuePosition = position };

    public static SessionStatus Starting(StartingStep step) => new() { Phase = SessionPhase.Starting, StartingStep = step };

    public static StartingStep? StepOf(ClusterPhase phase) => phase switch
    {
        ClusterPhase.Booting => StartingStep.CreatingNodes,
        ClusterPhase.NodesUp => StartingStep.StartingControlPlane,
        ClusterPhase.ControlPlaneReady => StartingStep.JoiningWorkers,
        _ => null,
    };

    public static SessionEndReason ToProto(EndReason reason) => reason switch
    {
        EndReason.Learner => SessionEndReason.Learner,
        EndReason.Idle => SessionEndReason.Idle,
        EndReason.MaxLifetime => SessionEndReason.MaxLifetime,
        EndReason.StartOver => SessionEndReason.StartOver,
        _ => SessionEndReason.Unspecified,
    };
}
