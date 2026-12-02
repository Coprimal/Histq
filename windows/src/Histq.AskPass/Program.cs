// histq-askpass.exe: GIT_ASKPASS and SSH_ASKPASS for git and ssh in Histq's network runs, which must never prompt.
// The Windows form of the Mac's GIT_ASKPASS=/usr/bin/false: no output, never reads stdin, exit 1, so any credential or
// passphrase prompt fails at once. A credential mode is added in phase 4 only if a probe needs it.
return 1;
