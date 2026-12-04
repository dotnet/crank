FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS build-env

COPY . .

ENV DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1

# Build self contained

RUN dotnet publish -c Release src/Microsoft.Crank.Agent --output /app --framework net10.0

# Build runtime image
# FROM mcr.microsoft.com/dotnet/aspnet:10.0-resolute
# Use SDK image as it is required for the dotnet tools
FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute

ARG CPUNAME=x86_64
ARG ENABLE_FIPS_MODE=false

# Install dotnet-symbols
RUN dotnet tool install -g dotnet-symbol
ENV PATH="${PATH}:/root/.dotnet/tools"

# Install dependencies
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        git \
        nghttp2-client \
        procps \
        cgroup-tools \
        curl \
        wget \
        nano \
        # dotnet performance repo microbenchmark dependencies
        libgdiplus \
        # libmsquic requirements
        gnupg2 \
        software-properties-common \
        # NativeAOT requirements
        clang \
        zlib1g-dev \
        libkrb5-dev \
        # .NET 9.0 requirement
        libc6 

# Install HTTP/3 support
RUN curl -fsSL https://packages.microsoft.com/keys/microsoft-2025.asc -o microsoft.asc && \
    echo d45224d594d969f084232deaaf97c58ca502a9d964c362d7aaef5a76e16b3dd1 microsoft.asc| sha256sum --check - && \
    gpg --dearmor -o /usr/share/keyrings/microsoft-prod.gpg microsoft.asc && \
    rm microsoft.asc && \
    echo 'deb [signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/ubuntu/26.04/prod resolute main' > /etc/apt/sources.list.d/microsoft.list && \
    apt-get update && \
    apt-get install -y libmsquic && \
    rm -rf /var/lib/apt/lists/*

ENV DEBIAN_FRONTEND=noninteractive
# Debug symbols can lag behind security updates, so failure to install them is non-fatal.
# ddebs redirects HTTPS to HTTP; signed-by still verifies the repository signatures.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        openssl libssl-dev \
    && if \
        apt-get install -y --no-install-recommends ubuntu-dbgsym-keyring \
        && echo 'deb [signed-by=/usr/share/keyrings/ubuntu-dbgsym-keyring.gpg] http://ddebs.ubuntu.com resolute main restricted universe multiverse' > /etc/apt/sources.list.d/ddebs.list \
        && echo 'deb [signed-by=/usr/share/keyrings/ubuntu-dbgsym-keyring.gpg] http://ddebs.ubuntu.com resolute-updates main restricted universe multiverse' >> /etc/apt/sources.list.d/ddebs.list \
        && apt-get update \
        && apt-get install -y --no-install-recommends openssl-dbgsym libssl3t64-dbgsym; \
    then \
        echo "OpenSSL debug symbols installed."; \
    else \
        echo "Warning: OpenSSL debug symbols could not be installed; continuing without them."; \
    fi \
    && openssl version

# Configure OpenSSL for FIPS-compliant cipher suites if $ENABLE_FIPS_MODE
RUN if [ "$ENABLE_FIPS_MODE" = "true" ]; then \
        echo "=== FIPS MODE ENABLED - Configuring OpenSSL ===" && \
        cat /etc/ssl/openssl.cnf && \
        echo "" >> /etc/ssl/openssl.cnf && \
        echo "openssl_conf = openssl_init" >> /etc/ssl/openssl.cnf && \
        echo "[openssl_init]" >> /etc/ssl/openssl.cnf && \
        echo "ssl_conf = ssl_sect" >> /etc/ssl/openssl.cnf && \
        echo "[ssl_sect]" >> /etc/ssl/openssl.cnf && \
        echo "system_default = system_default_sect" >> /etc/ssl/openssl.cnf && \
        echo "[system_default_sect]" >> /etc/ssl/openssl.cnf && \
        echo "CipherString = TLS_AES_256_GCM_SHA384:TLS_AES_128_GCM_SHA256:ECDHE-ECDSA-AES256-GCM-SHA384:ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-RSA-AES256-GCM-SHA384:ECDHE-RSA-AES128-GCM-SHA256:ECDHE-ECDSA-AES256-SHA384:ECDHE-ECDSA-AES128-SHA256:ECDHE-RSA-AES256-SHA384:ECDHE-RSA-AES128-SHA256" >> /etc/ssl/openssl.cnf && \
        echo "Groups = P-384:P-256:P-521" >> /etc/ssl/openssl.cnf && \
        echo "=== FIPS Configuration Applied ===" && \
        tail -15 /etc/ssl/openssl.cnf; \
    else \
        echo "=== FIPS MODE DISABLED ==="; \
    fi

# Install docker client
ENV DOCKER_VERSION=29.4.3
# Stream the binary to stdout: tar file creation fails under some amd64 emulators (Function not implemented).
RUN cd /tmp \
    && curl -fsSL "https://download.docker.com/linux/static/stable/${CPUNAME}/docker-${DOCKER_VERSION}.tgz" -o docker.tgz \
    && tar -xzOf docker.tgz docker/docker > /usr/bin/docker \
    && chmod +x /usr/bin/docker \
    && rm -f docker.tgz \
    && docker --version

# Install perfcollect
ADD https://raw.githubusercontent.com/microsoft/perfview/main/src/perfcollect/perfcollect /usr/bin/perfcollect
RUN chmod +x /usr/bin/perfcollect
RUN /usr/bin/perfcollect install

COPY --from=build-env /app /app

ENTRYPOINT [ "/app/crank-agent" ]
