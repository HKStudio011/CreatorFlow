using CreatorFlow.Core.Mcp;

namespace CreatorFlow.App
{
    public partial class App : Application
    {
        private readonly McpShutdownCoordinator _shutdown;

        public App(McpShutdownCoordinator shutdown)
        {
            InitializeComponent();
            _shutdown = shutdown;
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new MainPage()) { Title = "CreatorFlow.App" };
            window.Destroying += OnWindowDestroying;
            return window;
        }

        private async void OnWindowDestroying(object? sender, EventArgs e)
        {
            try
            {
                await _shutdown.ShutdownAsync();
            }
            catch
            {
                // The process-exit backstop observes the same bounded shutdown task.
            }
        }
    }
}
