# --- build ---
FROM golang:1.22-alpine AS build
WORKDIR /src
COPY go.mod ./
COPY *.go ./
RUN CGO_ENABLED=0 go build -trimpath -ldflags="-s -w" -o /bfrelay .

# --- run (tiny, no shell) ---
FROM scratch
COPY --from=build /bfrelay /bfrelay
ENV PORT=2846 HTTP_PORT=8080
EXPOSE 2846/tcp 2846/udp 8080/tcp
HEALTHCHECK --interval=15s --timeout=3s --start-period=3s --retries=3 CMD ["/bfrelay", "-healthcheck"]
USER 65534:65534
ENTRYPOINT ["/bfrelay"]
