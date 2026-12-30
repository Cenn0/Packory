# Pinned upstream source commit; update only after reproducible tests and license review.
FROM python:3.15.3-slim-bookworm@sha256:d774b04182cb28e408cc2857045ca7de23fcd4e813e901ea7c7038c0f43c8017
ENV PIP_DISABLE_PIP_VERSION_CHECK=1 PYTHONDONTWRITEBYTECODE=1
RUN apt-get update && apt-get install -y --no-install-recommends git && rm -rf /var/lib/apt/lists/*
RUN useradd --uid 1654 --no-create-home --home-dir /tmp scanner
RUN mkdir -p /work/in /work/out && chown -R 1654:1654 /work/in /work/out
RUN pip install --no-cache-dir 'skillspector @ git+https://github.com/NVIDIA/SkillSpector.git@091a509b3d6ba8ff5be528966e1f43c2e68cf214'
COPY --chown=scanner:scanner worker.py ai_worker.py /opt/packory/
USER 1654:1654
WORKDIR /tmp
ENTRYPOINT ["python", "/opt/packory/worker.py"]
