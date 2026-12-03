# The runtime image: SPMS's jupyter-acro without the parts only a researcher at a notebook uses. It keeps the same Python,
# every data-science library at SPMS's versions, and ACRO with SPMS's thresholds, so code that runs in the SPE runs the
# same here. It keeps pip: an image built on it (the federated runner) removes its own installers.
ARG BASE_IMAGE=federated.local/spms-datalake/spe-workbench-jupyter-acro:1.0.0
FROM ${BASE_IMAGE}

USER 0
# Each removed package, by what it is for:
#   jupyterlab, jupyterlab_server              the JupyterLab application
#   jupyter_server, notebook_shim, jupyter-events   the Jupyter server
#   jupyter_server_terminals, terminado        the browser terminal
#   ipykernel, debugpy                         the notebook kernel and its debugger
#   jupyterlab_git, nbgitpuller, nbdime        Git in JupyterLab
#   jupyterlab-lsp, jupyter-lsp, python-lsp-server, python-lsp-jsonrpc   code completion in the editor
#   jupyter_server_proxy, jupyter-server-mathjax, jupyter-resource-usage, odh_jupyter_trash_cleanup   server extensions
#   odh-elyra                                  the pipeline editor
#   jupyter_bokeh, jupyter_packaging           a JupyterLab extension and the tool that builds them
# Each must be installed (a new SPMS tag that drops or renames one stops the build, so this list is kept up to date), and
# removing them must leave no other package with a missing requirement (pip check).
RUN set -e; packages="jupyterlab jupyterlab_server \
        jupyter_server notebook_shim jupyter-events \
        jupyter_server_terminals terminado \
        ipykernel debugpy \
        jupyterlab_git nbgitpuller nbdime \
        jupyterlab-lsp jupyter-lsp python-lsp-server python-lsp-jsonrpc \
        jupyter_server_proxy jupyter-server-mathjax jupyter-resource-usage odh_jupyter_trash_cleanup \
        odh-elyra \
        jupyter_bokeh jupyter_packaging"; \
    python3 -c 'import importlib.metadata as m, sys; [m.version(p) for p in sys.argv[1:]]' $packages \
    && python3 -m pip uninstall -y -q $packages \
    && python3 -m pip check \
    && rm -f /opt/app-root/bin/start-notebook.sh \
    && rm -rf /opt/app-root/share/jupyter/kernels
USER 1001
ENTRYPOINT []
CMD ["python3"]
