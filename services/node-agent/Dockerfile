FROM golang:1.26.8-bookworm AS build
WORKDIR /src
COPY go.mod go.sum *.go ./
RUN CGO_ENABLED=0 go test ./... && CGO_ENABLED=0 go build -trimpath -buildvcs=false -ldflags='-s -w' -o /node-agent .
FROM scratch
COPY --from=build /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt
COPY --from=build /node-agent /node-agent
USER 65532:65532
ENTRYPOINT ["/node-agent"]
