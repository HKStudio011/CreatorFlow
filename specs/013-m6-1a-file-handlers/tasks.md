# M6.1A Built-in File Handlers Tasks

- [x] T001 Add `CreatorFlow.PluginSdk`, contracts and built-in `FileHandlerRegistry` with real file/text preview regressions.
- [x] T002 Update `Assets.razor` to use registry previews and fallback without an extension switch.
- [x] T003 Update `Canvas.razor` node mapping to use registry while preserving legacy unknown→Image and 25 MiB media previews.
- [x] T004 Run full DEFAULT/npm/sequential Windows+Linux builds and independent spec/security review, then convergence docs.

Dependencies: T001 → T002 → T003 → T004. No parallel implementation. M6.1B plugin loader và M6.2 previs nằm ngoài phạm vi.
