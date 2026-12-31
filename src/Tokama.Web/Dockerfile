# Build from the repository root:  docker build -f src/Tokama.Web/Dockerfile -t tokama-web .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo

# Restore first, so the layer is cached until a project file or a package version changes.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Tokama/Tokama.csproj src/Tokama/
COPY src/Tokama.Web/Tokama.Web.csproj src/Tokama.Web/
# For the processor that builds, here and at publish: without it every system's native libraries are published.
RUN dotnet restore src/Tokama.Web/Tokama.Web.csproj --use-current-runtime

COPY .editorconfig ./
COPY src/Tokama/ src/Tokama/
COPY src/Tokama.Web/ src/Tokama.Web/
# The release's version, such as 1.4.2. 0.0.0 is a build that nobody released: it never looks for a new one.
ARG VERSION=0.0.0
RUN dotnet publish src/Tokama.Web/Tokama.Web.csproj -c Release --no-restore --use-current-runtime --self-contained false \
    -p:Version="$VERSION" -o /app
# The command "tokama": the program that runs Tokama.Web.dll in its own folder, under a second name. The assembly keeps
# its name, because tokama.dll and Tokama.dll are one file on a Mac.
RUN cp /app/Tokama.Web /app/tokama
# The drawing library's licence and the notices of what is built into it travel with it.
RUN mkdir -p /app/licenses/SkiaSharp \
    && cp /root/.nuget/packages/skiasharp.nativeassets.linux.nodependencies/*/LICENSE.txt \
          /root/.nuget/packages/skiasharp.nativeassets.linux.nodependencies/*/THIRD-PARTY-NOTICES.txt \
          /app/licenses/SkiaSharp/
# The data folder, for the copy below: the image has no shell to make it. COPY takes what a folder holds and not the
# folder itself, so /data is made one level down, or it would lose its mode.
RUN mkdir -p /image && mkdir -m 700 /image/data

# Chiseled "-extra" image: ICU and time zone data included, small, no shell, runs as the non-root user "app" (UID 1654).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
# Copy first, then set the folder: the base image's user is not root, and a folder that WORKDIR makes would be its own.
COPY --from=build /app /app/
WORKDIR /app
# A new named volume takes its owner and its mode from the image: the app's user, and closed to everybody else.
COPY --from=build --chown=1654:1654 /image/ /
# By number, so that a tool that asks for "not root" can read it. It is the image's user "app".
USER 1654
# The image has no shell: "docker exec <container> tokama reset-password" finds the program here.
ENV PATH=/app:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
# The app listens on 8080. For another port on the machine, change the left number in compose.yaml.
EXPOSE 8080
ARG VERSION=0.0.0
ARG REVISION=
LABEL org.opencontainers.image.title="Tokama" \
      org.opencontainers.image.source="https://github.com/MojtabaTajik/tokama" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$REVISION"
ENTRYPOINT ["dotnet", "Tokama.Web.dll"]
