# The runtime image: SPMS's jupyter-acro without the parts only a researcher at a notebook uses. It keeps the same Python,
# every data-science library at SPMS's versions, and ACRO with SPMS's thresholds, so code that runs in the SPE runs the
# same here. It keeps pip: an image built on it (the federated runner) removes its own installers.
# BASE_IMAGE has no default: images/build.sh and the dev stack pass jupyter-acro of the tag in images/versions.env.
ARG BASE_IMAGE
FROM ${BASE_IMAGE}

USER 0
# The researcher-facing packages, listed with what each is for in removed-packages.txt. Each must be installed (a new SPMS
# tag that drops or renames one stops the build, so the list is kept up to date), and removing them must leave no other
# package with a missing requirement (pip check).
COPY removed-packages.txt /tmp/removed-packages.txt
RUN set -e; packages=$(grep -v '^#' /tmp/removed-packages.txt); \
    python3 -c 'import importlib.metadata as m, sys; [m.version(p) for p in sys.argv[1:]]' $packages \
    && python3 -m pip uninstall -y -q $packages \
    && python3 -m pip check \
    && rm -f /opt/app-root/bin/start-notebook.sh /opt/app-root/etc/jupyter/jupyter_server_config.py \
    && rm -rf /opt/app-root/share/jupyter/kernels /opt/app-root/share/jupyter/lab \
         /opt/app-root/share/jupyter/labextensions /opt/app-root/bin/utils /tmp/removed-packages.txt
USER 1001
ENTRYPOINT []
CMD ["python3"]
