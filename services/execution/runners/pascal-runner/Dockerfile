FROM golang:1.23-bookworm AS build
WORKDIR /src
COPY go.mod ./
COPY *.go ./
COPY security ./security
RUN mkdir -p /out \
  && CGO_ENABLED=0 GOOS=linux go build -trimpath -ldflags="-s -w" -o /out/runner . \
  && CGO_ENABLED=0 GOOS=linux go test -c -o /out/runner-tests . \
  && CGO_ENABLED=0 GOOS=linux go test -run '^TestPascalImageSandboxWakeupAndNetworkBoundary$' . \
  && gcc -c -fPIC -O2 -Wall -Wextra -Werror -fvisibility=hidden -fno-stack-protector -fno-builtin \
      -o /out/taskforge_pascal_sandbox_guard.o security/sandbox_guard.c \
  && gcc -shared -fPIC -O2 -Wall -Wextra -Werror -fstack-protector-strong -D_FORTIFY_SOURCE=2 \
      -Wl,-z,relro,-z,now,-z,noexecstack \
      -o /out/libtaskforge_sandbox.so security/sandbox_preload.c

# Mono 6.8 uses TCP loopback for the WinForms X11 wakeup channel. Mono 6.12
# uses a pipe, removing that conflict with the AF_UNIX-only image sandbox.
# Keep the native build on bookworm: its older glibc ABI also runs on trixie.
FROM debian:trixie-slim
ARG PABCNETC_URL=https://pascalabc.net/downloads/PABCNETC.zip
RUN apt-get update \
  && apt-get install -y --no-install-recommends \
    ca-certificates curl wget unzip p7zip-full \
    fpc binutils util-linux \
    mono-complete libgdiplus \
    xvfb xauth xdotool x11-utils openbox imagemagick \
    fonts-dejavu-core libgtk2.0-0t64 \
  && dpkg --compare-versions "$(dpkg-query -W -f='${Version}' libmono-system-windows-forms4.0-cil)" ge 6.12 \
  && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /opt/pabcnetc \
  && (curl -fL --retry 8 --retry-delay 5 --retry-all-errors --connect-timeout 20 \
        -A "Mozilla/5.0" \
        -e "https://pascalabc.net/ssyilki-dlya-skachivaniya" \
        -o /tmp/PABCNETC.zip \
        "$PABCNETC_URL" \
      || curl -fL --retry 8 --retry-delay 5 --retry-all-errors --connect-timeout 20 \
        -A "Mozilla/5.0" \
        -e "https://pascalabc.net/ssyilki-dlya-skachivaniya" \
        -o /tmp/PABCNETC.zip \
        http://pascalabc.net/downloads/PABCNETC.zip \
      || wget --tries=8 --timeout=30 --waitretry=5 \
        --user-agent="Mozilla/5.0" \
        --referer="https://pascalabc.net/ssyilki-dlya-skachivaniya" \
        -O /tmp/PABCNETC.zip \
        "$PABCNETC_URL") \
  && (7z x -y -bd -o/opt/pabcnetc /tmp/PABCNETC.zip >/tmp/pabcnetc-extract.log \
      || unzip -q -O cp866 /tmp/PABCNETC.zip -d /opt/pabcnetc \
      || unzip -q /tmp/PABCNETC.zip -d /opt/pabcnetc) \
  && found="$(find /opt/pabcnetc -maxdepth 8 -iname 'pabcnetc.exe' -print -quit)" \
  && if [ -z "$found" ]; then echo "pabcnetc.exe was not found after extraction"; cat /tmp/pabcnetc-extract.log 2>/dev/null || true; find /opt/pabcnetc -maxdepth 4 -type f | sed -n '1,120p'; exit 1; fi \
  && target="/opt/pabcnetc/pabcnetc.exe" \
  && if [ "$found" != "$target" ]; then ln -sfn "$found" "$target"; fi \
  && test -f "$target" \
  && rm -f /tmp/PABCNETC.zip /tmp/pabcnetc-extract.log

WORKDIR /app
COPY --from=build /out/runner /app/runner
COPY --from=build /out/taskforge_pascal_sandbox_guard.o /app/taskforge_pascal_sandbox_guard.o
COPY --from=build /out/libtaskforge_sandbox.so /app/libtaskforge_sandbox.so
COPY security/TaskForgeSandboxGuard.pas /tmp/TaskForgeSandboxGuard.pas
RUN mkdir -p /opt/taskforge/pascal-guard /tmp/mono-registry/LocalMachine \
  && fpc -O2 -Fu/opt/taskforge/pascal-guard -FU/opt/taskforge/pascal-guard /tmp/TaskForgeSandboxGuard.pas \
  && mkdir -p /tmp/tf-fpc-probe \
  && printf '%s\n' 'program Probe; uses TaskForgeSandboxGuard; begin writeln(42); end.' >/tmp/tf-fpc-probe/probe.pas \
  && fpc -O2 -Xs- -Fu/opt/taskforge/pascal-guard -FE/tmp/tf-fpc-probe /tmp/tf-fpc-probe/probe.pas \
  && readelf -Ws /tmp/tf-fpc-probe/probe | grep -E '[[:space:]]taskforge_pascal_sandbox_init$' \
  && rm -rf /tmp/tf-fpc-probe \
  && chmod -R a-w /opt/taskforge/pascal-guard \
  && chmod 0444 /app/taskforge_pascal_sandbox_guard.o /app/libtaskforge_sandbox.so \
  && rm -f /tmp/TaskForgeSandboxGuard.pas \
  && test -x "$(command -v fpc)" \
  && test -x "$(command -v mono)" \
  && test -x "$(command -v Xvfb)" \
  && test -x "$(command -v xdotool)" \
  && test -x "$(command -v convert)" \
  && test -f /opt/pabcnetc/pabcnetc.exe

ENV RUNNER_KIND=pascal \
    PORT=8080 \
    HOME=/tmp \
    MONO_REGISTRY_PATH=/tmp/mono-registry \
    PABCNETC=/opt/pabcnetc/pabcnetc.exe
EXPOSE 8080 9090
# Recent console compiler archives may omit Lng entirely. Without a language
# descriptor PascalABC.NET throws before parsing any program on Mono.
RUN if [ ! -d /opt/pabcnetc/Lng ]; then \
      mkdir -p /opt/pabcnetc/Lng/English \
      && printf 'English\nen\n1033\ndefault\n' > /opt/pabcnetc/Lng/English/.LanguageName; \
    fi
ENV LANG=C.UTF-8
# Graphics are an optional capability for now. Enable this gate explicitly with
# --build-arg TASKFORGE_GRAPHICS_SMOKE=1 to compile AND render under the production
# seccomp preload and runtime UID, then probe managed/native network denial.
ARG TASKFORGE_GRAPHICS_SMOKE=0
COPY --from=build /out/runner-tests /tmp/taskforge-pascal-tests
RUN if [ "$TASKFORGE_GRAPHICS_SMOKE" = "1" ]; then \
      TASKFORGE_REQUIRE_GRAPHABC=1 setpriv --reuid=65534 --regid=65534 --clear-groups \
        /tmp/taskforge-pascal-tests -test.run '^TestGraphABCImageSandboxRuntime$' -test.v; \
    elif [ "$TASKFORGE_GRAPHICS_SMOKE" != "0" ]; then \
      echo "TASKFORGE_GRAPHICS_SMOKE must be 0 or 1" >&2; exit 1; \
    fi \
  && rm -f /tmp/taskforge-pascal-tests
USER 65534:65534
ARG TASKFORGE_DEBUG_LOGS=1
ENV TASKFORGE_DEBUG_LOGS=${TASKFORGE_DEBUG_LOGS}
ENTRYPOINT ["sh", "-c", "if [ \"${TASKFORGE_DEBUG_LOGS:-0}\" = \"1\" ]; then echo \"[taskforge-debug] logs=on service=pascal-runner\"; export TF_LOG_LEVEL=debug; export RUST_LOG=\"${RUST_LOG:-debug}\"; else echo \"[taskforge-debug] logs=off service=pascal-runner\"; export TF_LOG_LEVEL=info; export RUST_LOG=\"${RUST_LOG:-info}\"; fi; test -f \"${PABCNETC:-/opt/pabcnetc/pabcnetc.exe}\" || { echo \"PascalABC.NET compiler was not found\" >&2; exit 127; }; exec /app/runner"]
