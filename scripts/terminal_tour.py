"""Drive the native terminal via Composit's seat; verify effects in its private working directory."""
from pathlib import Path
import os
from xml.sax.saxutils import escape
from time import monotonic, sleep


def prepare(work):
    # Preserve installed user font coverage (e.g. CJK) without using the real
    # home directory for shell state or font caches.
    fonts = Path(os.environ.get('XDG_DATA_HOME') or Path.home()/'.local/share')/'fonts'
    if fonts.is_dir():
        config = work/'config/fontconfig'
        config.mkdir(parents=True,exist_ok=True)
        (config/'fonts.conf').write_text('<fontconfig><dir>'+escape(str(fonts))+'</dir></fontconfig>')
    rc = work/'tour.bashrc'
    rc.write_text(r'''PS1='\[\e[1;36m\]wisp\[\e[0m\] $ '
HISTFILE=/dev/null
inspect() {
  printf '\n  Device: '; tty | tee device
  printf '  Grid:   '; stty size | tee grid
  printf '  TERM:   %s   (%s colors)\n\n' "$TERM" "$(tput colors)"
}
palette() {
  printf '\n  ANSI     '
  for c in {0..7}; do printf '\e[48;5;%sm    ' "$c"; done; printf '\e[0m\n  Bright   '
  for c in {8..15}; do printf '\e[48;5;%sm    ' "$c"; done
  printf '\e[0m\n\n  Grid     │ ┌───┬───┐ │  é   café   世界\n'
  printf '  Styles   │ \e[1mbold\e[0m / \e[3mitalic\e[0m / \e[4munderline\e[0m\n\n'
}
preview() {
  tput smcup; tput clear
  printf '\n  \e[1;36mAlternate screen\e[0m\n'; palette
  printf '  Press q to return to the shell.'
  read -rsn1 answer; tput rmcup; test "$answer" = q && touch alternate-ok
}
''')
    return ['--','/bin/bash','--noprofile','--rcfile',str(rc),'-i']


keys = dict(zip('1234567890',range(2,12))) | dict(zip('qwertyuiop',range(16,26))) | dict(zip('asdfghjkl',range(30,39))) | dict(zip('zxcvbnm',range(44,51))) | {' ':57,'\n':28,'-':12,'.':52,'>':52,'!':2}

def key(rpc,code,modifier=None):
    if modifier: rpc('keypress',keycode=modifier)
    rpc('keypress',keycode=code); rpc('keyrelease',keycode=code)
    if modifier: rpc('keyrelease',keycode=modifier)

def type_text(rpc,text):
    for c in text:
        key(rpc,keys[c.lower()],42 if c.isupper() or c in '>!' else None)

def wait_file(path):
    limit=monotonic()+4
    while not path.exists() or (path.name in ('device','grid','result') and not path.stat().st_size):
        if monotonic()>limit: raise RuntimeError('PTY did not produce '+str(path))
        sleep(.04)

def tour(rpc,hold,work,window):
    hold(1.2)
    type_text(rpc,'inspect\n'); wait_file(work/'device'); wait_file(work/'grid'); hold(1.2)
    if not (work/'device').read_text().startswith('/dev/pts/'): raise RuntimeError('Shell has no controlling PTY')
    initial=tuple(map(int,(work/'grid').read_text().split())); (work/'grid').unlink()
    type_text(rpc,'palette\n'); hold(2)
    type_text(rpc,'preview\n'); hold(1.8); type_text(rpc,'q'); wait_file(work/'alternate-ok'); hold(.5)
    rpc('resizewindow',id=window,width=840,height=500); hold(.6)
    type_text(rpc,'inspect\n'); wait_file(work/'grid'); resized=tuple(map(int,(work/'grid').read_text().split()))
    if not all(a>b>0 for a,b in zip(initial,resized)): raise RuntimeError(f'PTY grid failed to shrink: {initial} -> {resized}')
    type_text(rpc,'sleep 30\n'); hold(.6); key(rpc,46,29); hold(.4)  # Ctrl+C must interrupt foreground job
    # Correct a command in readline with the Left key and type a shifted letter.
    type_text(rpc,'echo OK > resut'); key(rpc,105); type_text(rpc,'l\n'); wait_file(work/'result')
    if (work/'result').read_text()!='OK\n': raise RuntimeError('Shell input did not survive PTY interrupt and line editing')
    type_text(rpc,'cat result\n'); hold(1.2)
    print('Interactive PTY:',(work/'device').read_text().strip(), 'grid:',initial,'->',resized,flush=True)

def quit_shell(rpc): type_text(rpc,'exit 7\n')
