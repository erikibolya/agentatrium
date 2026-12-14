using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Wraps the read-only reviewer gate with the project's review policy. The inner gate only records
/// evidence; this decorator either leaves an approved run for a human, merges an approved run in
/// autonomous mode, or returns a rejected/errored run to the queue automatically.
/// </summary>
public sealed class ReviewPolicyGate(
    ReviewGate inner,
    IReviewDecisionCoordinator decisions,
    ILogger<ReviewPolicyGate> logger) : IReviewGate
{
    public async Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        var review = await inner.ReviewAsync(outcome, claim, cancellationToken);
        await ApplyAsync(outcome.RunId, claim.TaskId, review, cancellationToken);
        return review;
    }

    public async Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        var review = await inner.ReviewAsync(outcome, taskId, cancellationToken);
        await ApplyAsync(outcome.RunId, taskId, review, cancellationToken);
        return review;
    }

    private async Task ApplyAsync(
        Guid? runId,
        Guid taskId,
        ReviewGateResult review,
        CancellationToken cancellationToken)
    {
        if (runId is not { } id)
        {
            return;
        }

        // A conflict means another owner is still producing the verdict. Applying the policy now
        // would either act on an older approval or return the run to the queue while its reviewer
        // is still running.
        if (review.IsConflict)
        {
            logger.LogInformation(
                "Review policy for run {RunId} task {TaskId} skipped: another reviewer attempt owns the run ({Code}).",
                id,
                taskId,
                review.ErrorCode);
            return;
        }

        try
        {
            var decision = await decisions.ApplyGateResultAsync(id, taskId, review, cancellationToken);
            if (decision.Applied)
            {
                logger.LogInformation(
                    "Review policy for run {RunId} task {TaskId}: {Message}",
                    id,
                    taskId,
                    decision.Message);
            }
            else if (!decision.Succeeded)
            {
                logger.LogWarning(
                    "Review policy for run {RunId} task {TaskId} did not apply: {Failure} {Message}",
                    id,
                    taskId,
                    decision.Failure,
                    decision.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The reviewer approval is durable. A policy failure leaves the task in Review and the
            // next recovery tick retries the same idempotent policy step.
            logger.LogError(
                ex,
                "The review policy for run {RunId} task {TaskId} threw; the task stays in Review for the next tick.",
                id,
                taskId);
        }
    }
}
