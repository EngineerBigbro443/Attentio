Put the Virtual Display Driver's own installer in this folder.

Attentio.iss looks for it here and, when it finds it, adds an optional
"Install the virtual display driver" step to the setup wizard that runs the
vendor's installer silently before Attentio starts.

Using the vendor's own installer rather than reimplementing it matters: a
Virtual Display Driver is an Indirect Display Driver, so there is no
hardware for Windows to enumerate. Staging the .inf with pnputil is not
enough - something has to create a root device node as well, and the
driver's certificate has to be trusted. The vendor's installer already does
all of that, and has been tested doing it.

After copying the file in, set VddSetup near the top of Attentio.iss to its
exact filename, and VddSilentArgs to that installer's silent switch:

    Inno Setup based  ->  /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
    NSIS based        ->  /S
    Windows Installer ->  /qn /norestart       (for a .msi, see below)

For a .msi, set VddSetup to the .msi name and the script runs it through
msiexec automatically.

This folder is in .gitignore: the driver is someone else's to distribute.
