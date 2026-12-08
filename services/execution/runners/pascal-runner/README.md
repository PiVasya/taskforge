# pascal-runner

Unified TaskForge Pascal execution service.

One Docker image and one long-lived Go process contain every Pascal toolchain used by TaskForge:

- Free Pascal (`fpc`) for regular `pascal` code tasks;
- PascalABC.NET (`pabcnetc.exe` + Mono) for regular `pascalabc` code tasks;
- PascalABC.NET + GraphABC/X11 helpers for image/render tasks.

HTTP contract:

- `GET /health`
- `GET /ready`
- `POST /run`
- `POST /run/tests`
- `POST /run-tests`
- `POST /render`
- `POST /render/debug`

The image installs FPC, PascalABC.NET, Mono, Xvfb, Openbox, ImageMagick and the remaining render helpers directly. It does not inherit from, start, or require an `image-pascal-runner` image/service.

The runtime uses Debian trixie and Mono 6.12 or newer. Mono 6.8's WinForms X11
backend uses TCP loopback to wake its event loop; Mono 6.12 uses a pipe. This
removes the wakeup channel's need for TCP. The existing image seccomp policy
still permits Unix-domain sockets for X11 and rejects IPv4/IPv6 sockets. No extra
network permission, privileged container or nested namespace is needed.

Graphics are currently optional and do not block an ordinary image build.
Every build still checks the production image seccomp boundary: local pipes and
Unix sockets work, while IPv4/IPv6 sockets are denied.

Enable the graphical runtime check with Docker build argument
`TASKFORGE_GRAPHICS_SMOKE=1`. This runs `TestGraphABCImageSandboxRuntime` as UID
65534 with the production sandbox preload. It compiles a real GraphABC program,
renders and checks its PNG, then checks native and managed IPv4/IPv6 denial.
Missing tools or a failed render fail this explicitly requested gate. Outside
Docker, enable the same Go test with `TASKFORGE_REQUIRE_GRAPHABC=1`; otherwise
it reports an explicit skip.
