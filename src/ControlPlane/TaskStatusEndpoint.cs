internal static class TaskStatusEndpoint
{
    internal static void Map(
        IEndpointRouteBuilder app,
        Func<Guid, UpdateTaskStatusRequest, CancellationToken, Task<TransitionResult>> apply)
    {
        app.MapPost("/tasks/{id:guid}/status", async (Guid id, UpdateTaskStatusRequest request, CancellationToken cancellationToken) =>
        {
            if (!TaskStatusTransitions.IsKnownStatus(request.Status))
                return Results.BadRequest(new { error = "Unsupported status." });
            if (request.Status == TaskStatuses.Approved)
                return Results.BadRequest(new { error = "Use the operator-authorized approval endpoint." });

            var transition = await apply(id, request, cancellationToken);
            if (transition.Outcome != TransitionOutcome.Accepted)
                return TransitionHttpResult.Error(transition);

            return Results.Ok(new { id, status = request.Status, execution = request.Execution });
        })
            .WithName("UpdateTaskStatus")
            .WithSummary("Update task status")
            .WithDescription("Updates a task's status, attempt count, result, and error details.")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status404NotFound);
    }

}

internal static class TransitionHttpResult
{
    internal static IResult Error(TransitionResult transition) => transition.Outcome switch
    {
        TransitionOutcome.NotFound => Results.NotFound(),
        TransitionOutcome.Conflict => Results.Conflict(new { error = transition.Error }),
        TransitionOutcome.Invalid => Results.BadRequest(new { error = transition.Error }),
        _ => throw new InvalidOperationException("Expected a rejected transition.")
    };
}
