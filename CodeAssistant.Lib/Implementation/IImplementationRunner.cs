namespace CodeAssistant.Lib.Implementation
{
    public interface IImplementationRunner
    {
        Task<ImplementationResult> RunAsync(
            ImplementationRequest request,
            IImplementationInteraction interaction,
            CancellationToken cancellationToken);
    }
}
