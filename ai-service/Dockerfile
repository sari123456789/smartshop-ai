# syntax=docker/dockerfile:1
# SmartShop AI service (FastAPI + Google ADK), private Cloud Run service.
#   docker build -t smartshop-ai ai-service
# Behind a TLS-inspecting proxy (e.g. NetFree locally), pass its public root CA for the install step only:
#   docker build --secret id=extra_ca,src=<path-to-ca.pem> -t smartshop-ai ai-service
FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    APP_ENV=production \
    PORT=8080

WORKDIR /app
RUN useradd --system --uid 10001 --no-create-home --shell /usr/sbin/nologin appuser

# Pinned dependencies first for layer caching. The optional extra CA is a BuildKit secret:
# it is mounted only during this RUN and never written to an image layer. TLS verification stays on.
COPY requirements.txt requirements-mcp.txt ./
RUN --mount=type=secret,id=extra_ca,required=false \
    if [ -s /run/secrets/extra_ca ]; then \
        cat /etc/ssl/certs/ca-certificates.crt /run/secrets/extra_ca > /tmp/ca-bundle.pem \
        && pip install --cert /tmp/ca-bundle.pem -r requirements.txt \
        && rm /tmp/ca-bundle.pem; \
    else \
        pip install -r requirements.txt; \
    fi

COPY app ./app

USER 10001
EXPOSE 8080
# Cloud Run sets PORT; exec makes uvicorn PID 1 so it receives SIGTERM directly.
CMD ["sh", "-c", "exec uvicorn app.main:app --host 0.0.0.0 --port ${PORT}"]
