# spe-runtime-jupyter-acro

SPMS's `jupyter-acro` workbench image without the parts that only a researcher at a notebook uses. The federated runner is built on it, so code that runs in the researcher's SPE runs the same at a hospital.

| | |
|---|---|
| Name | `<registry>/spms-datalake/spe-runtime-jupyter-acro:<tag>`, with the same tag as the `jupyter-acro` it is built from |
| Built from | `<registry>/spms-datalake/spe-workbench-jupyter-acro:<tag>`, built from SPMS's repo (`upstream/spms-spe-workbench-images`) |
| Tag | `SPMS_TAG` in `images/versions.env`; the submodule must be at that tag |
| Build | `images/build.sh` builds both images and runs `images/check-runtime.sh` on this one |

## What stays

Everything in `jupyter-acro` that code uses: Python 3.12, every data-science library at SPMS's versions, and ACRO 1.1.0 with SPMS's thresholds (`safe_threshold: 10`, read-only). pip stays, so an image built on this one can install its own files; the runner removes every installer afterwards.

## What is removed

Only these 23 packages, by what they are for. `removed-packages.txt` is the list the build uses, and `runner/test.sh` checks that the runner has every other library of `jupyter-acro`. The build stops if a listed package is not installed, or if removing them leaves another package with a missing requirement (`pip check`).

| Packages | What they are for |
|---|---|
| `jupyterlab`, `jupyterlab_server` | the JupyterLab application |
| `jupyter_server`, `notebook_shim`, `jupyter-events` | the Jupyter server |
| `jupyter_server_terminals`, `terminado` | the browser terminal |
| `ipykernel`, `debugpy` | the notebook kernel and its debugger |
| `jupyterlab_git`, `nbgitpuller`, `nbdime` | Git in JupyterLab |
| `jupyterlab-lsp`, `jupyter-lsp`, `python-lsp-server`, `python-lsp-jsonrpc` | code completion in the editor |
| `jupyter_server_proxy`, `jupyter-server-mathjax`, `jupyter-resource-usage`, `odh_jupyter_trash_cleanup` | server extensions |
| `odh-elyra` | the pipeline editor |
| `jupyter_bokeh`, `jupyter_packaging` | a JupyterLab extension, and the tool that builds them |

The build also removes what pip didn't install for those packages: `start-notebook.sh` (the image's launcher), the notebook kernel definitions, JupyterLab's assets and extensions (`share/jupyter/lab`, `share/jupyter/labextensions`), the image's Jupyter server configuration and Elyra's setup scripts (`bin/utils`).

These stay, because they are libraries and not part of the notebook application: `ipython`, `ipywidgets` (with its widget assets; `codeflare-sdk` needs it), `jupyter_core`, `jupyter_client`, `nbformat`, `nbclient` and `nbconvert`. Their commands (`jupyter`, `jupyter-nbconvert` and others) can't start a server or a kernel, as neither is installed.

The image is about the same size as `jupyter-acro` (7.1 GB): the removed packages are a small part of it.

## Moving to SPMS's repo

This folder is meant to move to SPMS's repo, next to `jupyter-acro`, so that SPMS builds and publishes the runtime image with each tag. Until then it is built here, from the submodule. After the move, production uses the runtime image SPMS publishes, by digest, and this folder is removed.

## Moving to a new SPMS tag

1. In `upstream/spms-spe-workbench-images`, check out the new tag, and commit the submodule.
2. Set `SPMS_TAG` and a new `RUNNER_VERSION` in `images/versions.env` (see `runner/README.md`, "Moving to a new SPMS tag").
3. Run `images/build.sh`. If a package listed above is gone or renamed, the build stops: update `removed-packages.txt` and the table above.
4. Give the runner a new version (see `runner/README.md`).
