FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

# Install FFmpeg development libraries for encoder
RUN apt-get update -qq && \
    apt-get install -y --no-install-recommends \
        libavcodec-dev libavutil-dev libswscale-dev gcc libc6-dev && \
    rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY Composit.fsproj ./
RUN dotnet restore

COPY src/ src/
COPY qemu-test/ qemu-test/
COPY web/ web/

# Build the C helper and the .NET app
RUN cc -shared -o libcomposit_ffmpeg.so -fPIC src/ffmpeg_helpers.c \
        -lavcodec -lavutil -lswscale && \
    dotnet publish -c Release -o /app/publish && \
    cp libcomposit_ffmpeg.so /app/publish/

# Runtime stage - use SDK image since runtime base may differ in package versions
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime

# FFmpeg runtime libs (package names match SDK base)
RUN apt-get update -qq && \
    apt-get install -y --no-install-recommends \
        libavcodec60 libavutil58 libswscale7 && \
    rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish .

# Streaming ports
EXPOSE 9000/udp
EXPOSE 9001/tcp

ENTRYPOINT ["./Composit", "--headless", "--stream-port", "9000", "--ws-port", "9001"]
