"""Three native clients on one wm2 workspace; all input goes through Composit's seat."""
from pathlib import Path
from shutil import copyfile
from time import monotonic, sleep

from terminal_tour import key, type_text, wait_file


def record(dev, work, pdf, rpc, hold, launch, live, term_id):
    desk = work/'Desktop'
    desk.mkdir()
    source = desk/'Rope.fs'
    copyfile(dev/'rbt-wisp/editor/Rope.fs', source)
    document = desk/pdf.name
    copyfile(pdf, document)
    (desk/'Sources').mkdir()
    for filename in ('EditorState.fs','FSharpSyntax.fs','TextTransform.fs'):
        copyfile(dev/'rbt-wisp/editor'/filename, desk/'Sources'/filename)

    def place(wid, x, y, w, h):
        rpc('resizewindow',id=wid,width=w,height=h)
        rpc('movewindow',id=wid,x=x,y=y)
        rpc('focuswindow',id=wid)
    def focus_terminal():
        # TestControl numbers the current stacking list, not persistent windows.
        window = next(w for w in rpc('windows') if w['appId']=='rbt-terminal')
        rpc('focuswindow',id=window['id'])


    def click(x,y):
        rpc('movemouse',x=x,y=y); rpc('mousedown',x=x,y=y); rpc('mouseup',x=x,y=y)

    def application(project, name, title, argument, geometry):
        dll = dev/'rbt-wisp'/project/'bin/Debug/net10.0'/(name+'.dll')
        process = launch(dll,argument,name)
        deadline = monotonic()+25
        while monotonic()<deadline:
            live(process,name)
            window = next((w for w in rpc('windows') if w['title']==title),None)
            if window:
                place(window['id'],*geometry)
                sleep(.8); live(process,name)
                print('Native desktop client:',window['appId'], argument.name, flush=True)
                return process
            sleep(.1)
        raise RuntimeError(f'{title} did not map its Wayland surface')

    def command(text):
        for c in text:
            type_text(rpc,c); hold(.1)
        type_text(rpc,'\n'); hold(.7)

    place(term_id,24,112,1000,620)
    editor = application('editor','Editor','Editor — Wisp',source,(132,24,1000,680))
    hold(2.5)
    key(rpc,109); hold(1.3)  # Page Down / Page Up in the actual editor
    key(rpc,104); hold(1.4); live(editor,'Editor')
    click(32,166)  # wm2 raises a window from its tab, not its client area
    if rpc('windows')[0]['appId']!='rbt-terminal': raise RuntimeError('Terminal tab did not raise its window')
    focus_terminal(); hold(.6)
    command('cd Desktop'); command('ls'); command('wc -l Rope.fs'); command('tty')
    # Configure MC through its documented ini, not a substitute TUI. No user preferences are touched.
    mcdir = work/'config/mc'; mcdir.mkdir(parents=True,exist_ok=True)
    (mcdir/'ini').write_text('[Midnight-Commander]\nconfirm_exit=false\n')
    command('mc -u'); hold(2.)
    # Check that the program actually took over this terminal's foreground process group.
    def running_mc():
        for path in Path('/proc').glob('[0-9]*/stat'):
            try:
                data = path.read_text(); fields = data[data.rindex(')')+2:].split()
                if '(mc)' in data and fields[2]==fields[5] and (path.parent/'cwd').resolve()==desk:
                    return True
            except (FileNotFoundError, PermissionError, ProcessLookupError):
                pass
        return False
    if not running_mc(): raise RuntimeError('Midnight Commander never took the foreground PTY')
    key(rpc,108); hold(.6); key(rpc,28); hold(1.5)  # enter Sources
    key(rpc,15); hold(.6); key(rpc,68); hold(.8)    # other pane, F10 to quit
    type_text(rpc,'echo ok > done\n'); wait_file(desk/'done')
    if (desk/'done').read_text().strip()!='ok': raise RuntimeError('Shell did not resume after mc')

    viewer = application('pdfviewer','PdfViewer','PdfViewer — Wisp',document,(64,48,1020,684))
    hold(3.); key(rpc,106); hold(2.5); key(rpc,105); hold(1.5)
    live(viewer,'PdfViewer'); live(editor,'Editor')
    focus_terminal()  # exit-status probe after the last recorded frame
