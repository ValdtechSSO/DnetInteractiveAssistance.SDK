# Source verification

Start from an approved commit or compare the downloaded archive against a separately trusted SHA-256. From the extracted root run `python3 release/check.py` with Python 3.11+. The inventory excludes itself. Use a tool that preserves executable bits.

For a ZIP without Git metadata use a new directory outside any repository, initialize Git with `git init -b main`, stage the verified files with `git add .` and make a local commit before bootstrapping. The local commit is only for local build metadata. Use the tagged Git checkout for official provenance. Never push a reconstruction.

Con un ZIP, comprueba la huella contra una referencia independiente y ejecuta `python3 release/check.py` antes de compilar. Inicializa un repositorio local en una carpeta nueva con `git init -b main`, añade los archivos verificados y crea un commit local para las herramientas de compilación. Para reproducir la revisión oficial utiliza el clon de la etiqueta aprobada.

Maintainers review changed paths and modes, stage only intended files, run `python3 release/check.py --record` in a clean source checkout and review the resulting diff before committing it. CI runs verification without refreshing the inventory. Use `python3 release/check.py --archive` from a verified clean checkout to create the source ZIP and checksums. No package registry credentials are required.
