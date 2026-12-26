namespace Microsoft.Extensions.AI
{
    public class VllmQwen4ChatClient : VllmQwen3NextChatClient
    {
        protected override bool ForceQwen4Profile => true;

        public VllmQwen4ChatClient(
            string endpoint,
            string? token = null,
            string? modelId = "qwen4-35b-a3b",
            HttpClient? httpClient = null,
            VllmApiMode apiMode = VllmApiMode.ChatCompletions)
            : base(endpoint, token, modelId, httpClient, apiMode)
        {
        }
    }
}
