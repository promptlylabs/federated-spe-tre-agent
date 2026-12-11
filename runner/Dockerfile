# Base: the runtime image, jupyter-acro without its researcher-facing parts (jupyter-acro-runtime in the submodule
# upstream/spms-spe-workbench-images). It has the SPE's Python 3.12, its data-science libraries and ACRO 1.1.0 with the research
# environment's thresholds, so code that runs in the SPE runs the same here. images/build.sh builds it from the submodule at SPMS_TAG;
# a published runner is built on the runtime image by digest (BASE_IMAGE=<name>@sha256:...), and the build refuses any
# other base unless ALLOW_UNPINNED_BASE=1, which only local builds (runner/test.sh, the dev stack) pass. See
# runner/README.md, "Base image". BASE_IMAGE and RUNNER_VERSION have no default.
ARG BASE_IMAGE
FROM --platform=linux/amd64 ${BASE_IMAGE} AS base

FROM base AS test
USER 0
RUN python3 -m pip install --no-cache-dir -q pytest==8.3.3
# The hospitals' code scan, as the workbench has it, for check-analysis's tests: the Agent's pinned Semgrep in its own
# venv and the Agent's default rules (runner/test.sh passes them as the build context scanrules).
COPY --from=scanrules requirements.txt /tmp/semgrep-requirements.txt
COPY --from=scanrules default.yaml /opt/app-root/share/federated/scan-rules.yaml
RUN python3 -m venv /opt/semgrep \
    && /opt/semgrep/bin/pip install --no-cache-dir -q --require-hashes -r /tmp/semgrep-requirements.txt \
    && rm /tmp/semgrep-requirements.txt
USER 1001
COPY src/run_analysis /opt/runner/src/run_analysis
COPY tests /opt/runner/tests
ENV PYTHONPATH=/opt/runner/src
WORKDIR /opt/runner
ENTRYPOINT []
CMD ["python3", "-m", "pytest", "-q", "-p", "no:cacheprovider", "tests"]

FROM base AS runner
ARG BASE_IMAGE
# The base's name for the label, when BASE_IMAGE is a build context's name (the dev stack) rather than the image's.
ARG BASE_NAME=${BASE_IMAGE}
ARG RUNNER_VERSION
ARG ALLOW_UNPINNED_BASE
RUN test -n "$RUNNER_VERSION" || { echo "RUNNER_VERSION is not set (see images/versions.env)" >&2; exit 1; }
RUN case "$BASE_IMAGE" in *@sha256:*) ;; *) test "$ALLOW_UNPINNED_BASE" = 1 || { \
      echo "BASE_IMAGE $BASE_IMAGE is not pinned by digest (<name>@sha256:...); see runner/README.md" >&2; exit 1; } ;; esac
LABEL org.opencontainers.image.title="federated-runner" \
      org.opencontainers.image.version="${RUNNER_VERSION}" \
      org.opencontainers.image.base.name="${BASE_NAME}"
USER 0
COPY src/run_analysis /tmp/run_analysis
# Only run-analysis: check-analysis, convert-notebook and the templates (in the package) are for the researcher's SPE.
COPY --chmod=0755 bin/run-analysis /opt/app-root/bin/run-analysis
COPY list-libraries.py /tmp/list-libraries.py
RUN cp -r /tmp/run_analysis "$(python3 -c 'import sysconfig; print(sysconfig.get_paths()["purelib"])')/run_analysis" \
    && rm -rf /tmp/run_analysis
# Researcher code must not install packages. Remove every installer: the venv's
# pip, uv, micropipenv and virtualenv (which carries its own pip wheel), the
# system Python 3.12's pip, and the pip and setuptools wheels that ensurepip
# installs from (RHEL ships them as rpm packages, not in ensurepip/_bundled).
RUN python3 -m pip uninstall -y -q uv micropipenv virtualenv pip \
    && rpm -e --nodeps python3.12-pip python3.12-pip-wheel python3-pip-wheel python3-setuptools-wheel \
    && rm -f /opt/app-root/bin/pip* /opt/app-root/bin/uv /opt/app-root/bin/uvx \
         /opt/app-root/bin/micropipenv /opt/app-root/bin/virtualenv \
    && chmod -R a-w "$(python3 -c 'import acro, os; print(os.path.dirname(acro.__file__))')" \
    && mkdir -p /opt/runner \
    && python3 /tmp/list-libraries.py > /opt/runner/libraries.txt \
    && rm /tmp/list-libraries.py
# OpenShift runs the pod as a random user ID in group 0, so /outputs is
# writable by group 0, not only by user 1001.
RUN mkdir -p /outputs && chown 1001:0 /outputs && chmod 0775 /outputs
# The root file system is read-only in the pod, so libraries that need a scratch or cache directory (matplotlib,
# tempfile, joblib) use /tmp, which the pod mounts as a writable emptyDir. It is never part of the output.
ENV TMPDIR=/tmp MPLCONFIGDIR=/tmp/matplotlib
USER 1001
ENTRYPOINT []
CMD ["run-analysis"]
