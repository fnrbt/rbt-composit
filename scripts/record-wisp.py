#!/usr/bin/env python3
"""Record Wisp's native xdg_toplevel on a private wm2 Composit desktop.

Build Rbt.Composit and the gallery with the local Wayland transport first, e.g.:
  compositor=$(scripts/build-headless-local.sh)
  dotnet build ../rbt-wisp/tk86/gallery/Gallery.fsproj
  scripts/record-wisp.py --composit "$compositor"
Pass --composit or --app to select the built DLLs. Requires dotnet, Xvfb (offscreen Xft only)
and ffmpeg. No access to the host display, session bus or DRM seat is needed.

By default frames are test-control screenshots (10 fps) piped to ffmpeg. --encoder-record
instead has Composit record its own output (test-control startrecord/stoprecord) at
--record-fps, optionally limited to --record-region X,Y,W,H in output coordinates.
"""
import argparse
from contextlib import ExitStack
import signal
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess as sp
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
TITLE = 'Wisp Native Controls'
FPS = 10


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--composit', type=Path, default=ROOT/'bin/Release/net10.0/Rbt.Composit.dll')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--terminal', action='store_true', help='exercise the direct PTY terminal (no DISPLAY or Xvfb)')
    mode.add_argument('--desktop', metavar='PDF', type=Path, help='record the F# editor, terminal, Midnight Commander and PDF viewer')
    mode.add_argument('--office', action='store_true', help='record Word and Spreadsheet editing private copies of the Office demo files')
    parser.add_argument('--app', type=Path)
    parser.add_argument('--encoder-record', action='store_true',
                        help="record with the compositor's encoder (startrecord/stoprecord) instead of screenshots")
    parser.add_argument('--record-fps', type=int, default=30, help='frame rate for --encoder-record (default 30)')
    parser.add_argument('--record-region', metavar='X,Y,W,H',
                        help='crop for --encoder-record in output coordinates (default: whole output)')
    parser.add_argument('--record-quality', type=int, help='constant-quality level for --encoder-record (0-51, default 16)')
    parser.add_argument('output', type=Path, nargs='?')
    args = parser.parse_args()
    if args.desktop:
        args.desktop = args.desktop.resolve()
        if not args.desktop.is_file() or not shutil.which('mc'):
            parser.error('--desktop requires a PDF file and Midnight Commander on PATH')
        args.terminal = True  # start the same native PTY used in terminal-only mode
    title = 'wisp-word' if args.office else ('Rbt Terminal' if args.terminal else TITLE)
    if args.app is None:
        args.app = ROOT.parent/('rbt-term/src/Rbt.Term.Wisp/bin/Debug/net10.0/Rbt.Term.Wisp.dll' if args.terminal else 'rbt-wisp/tk86/gallery/bin/Debug/net10.0/Gallery.dll')
        if args.office: args.app = ROOT.parent/'rbt-office/word-wisp/bin/Debug/net10.0/Rbt.WordWisp.dll'
    if args.output is None:
        args.output = ROOT/'desktop-tour.mp4' if args.desktop else (ROOT.parent/'rbt-term/rbt-term-wm2.mp4' if args.terminal else ROOT/'wisp-wm2.mp4')
        if args.office: args.output = ROOT/'office-tour.mp4'
    dotnet = os.environ.get('DOTNET') or shutil.which('dotnet')
    if not dotnet or not all(p.is_file() for p in (args.composit,args.app)):
        parser.error('dotnet and built compositor/client DLLs are required')
    with tempfile.TemporaryDirectory(prefix='wisp-wm2-') as tmp, ExitStack() as cleanup:
        work = Path(tmp)
        env = dict(os.environ, XDG_RUNTIME_DIR=tmp, HOME=tmp, XDG_CONFIG_HOME=tmp+'/config',
                   XDG_CACHE_HOME=tmp+'/cache', XDG_DATA_HOME=tmp+'/data', LIBGL_ALWAYS_SOFTWARE='1')
        for k in ('DISPLAY','WAYLAND_DISPLAY','DBUS_SESSION_BUS_ADDRESS','XDG_SESSION_ID','XAUTHORITY'):
            env.pop(k,None)
        with socket.socket() as s:
            s.bind(('127.0.0.1',0)); port = s.getsockname()[1]
        def start(cmd, name, environment, **kwargs):
            log = cleanup.enter_context((work/(name+'.log')).open('w'))
            p = sp.Popen(cmd, env=environment, cwd=work, stderr=log, stdout=log, start_new_session=True, **kwargs)
            def stop():
                if p.poll() is None:
                    os.killpg(p.pid, signal.SIGTERM)
                    try: p.wait(3)
                    except sp.TimeoutExpired: os.killpg(p.pid, signal.SIGKILL); p.wait()
            cleanup.callback(stop)
            return p
        def live(p,name):
            if p.poll() is not None:
                raise RuntimeError(f'{name} exited ({p.returncode}):\n'+(work/(name+'.log')).read_text()[-6000:])
        wm = start([dotnet,str(args.composit.resolve()),'--headless','--theme','wm2','--no-panel',
                    '--resolution','1400x940' if args.office else '1200x800','--test-control-port',str(port)],'wm',env)
        deadline = time.monotonic()+20
        while True:
            live(wm,'wm')
            try: sock = socket.create_connection(('127.0.0.1',port),.2); break
            except OSError:
                if time.monotonic()>deadline: raise RuntimeError('No Composit control socket: '+(work/'wm.log').read_text()[-3000:])
                time.sleep(.1)
        cleanup.enter_context(sock); sock.settimeout(8)
        io = cleanup.enter_context(sock.makefile('rwb'))
        def rpc(cmd, **params):
            io.write((json.dumps(dict(cmd=cmd,args=params))+'\n').encode()); io.flush()
            response=json.loads(io.readline())
            if not response['success']: raise RuntimeError(f'{cmd}: {response}')
            return response['data']
        # Use the compositor's second workspace; leave its sample apps on the first.
        for cmd,key in [('keypress',125),('keypress',3),('keyrelease',3),('keyrelease',125)]:
            rpc(cmd,keycode=key)
        wl, = [p for p in work.glob('wayland-*') if p.is_socket()]
        app_cmd = [dotnet,str(args.app.resolve())]
        if args.office:
            from office_tour import prepare, tour_office
            document, workbook = prepare(work,ROOT.parent)
            app_cmd.append(str(document))
        if args.terminal:
            from terminal_tour import prepare, tour, quit_shell
            app_cmd += prepare(work)
        else:
            app_cmd = ['xvfb-run','-a','-s','-screen 0 1024x768x24 -nolisten tcp'] + app_cmd
        app = start(app_cmd,'app',dict(env,WAYLAND_DISPLAY=wl.name))
        deadline = time.monotonic()+20
        while True:
            live(app,'app'); windows=rpc('windows')
            win = next((w for w in windows if w['title']==title and w['appId']==title.lower().replace(' ','-') and w['width']>0),None)
            if win: break
            if time.monotonic()>deadline: raise RuntimeError(f'No native {title} toplevel: {windows}; '+(work/'app.log').read_text()[-3000:])
            time.sleep(.1)
        print('Native Composit toplevel:',win,flush=True)
        width,height=(1200,820) if args.office else (960,620)
        rpc('resizewindow',id=win['id'],width=width,height=height)
        size=rpc('screensize'); x=(size['width']-width)//2; y=(size['height']-height)//2
        rpc('movewindow',id=win['id'],x=x,y=y); rpc('focuswindow',id=win['id']); time.sleep(.5)
        # The framebuffer comes from Composit, not from Xvfb or an app screenshot.
        output=args.output.resolve(); tmpvideo=work/'capture.mp4'; frame=work/'frame.png'
        # PNG readbacks are fenced on the compositor thread; the raw PPM route can tear.
        # Locate the actual client rectangle after wm2 has laid out its vertical title tab.
        deadline=time.monotonic()+12
        if args.terminal: x+=25; y+=8  # wm2 client offset from outer window origin
        while not args.terminal and not args.office:
            rpc('screenshot',path=str(frame))
            rgb=sp.check_output(['ffmpeg','-v','error','-i',str(frame),'-pix_fmt','rgb24','-f','rawvideo','-'])
            offset=rgb.find(bytes((25,48,62))*width)
            if offset>=0 and offset%3==0:
                y,x=divmod(offset//3,size['width']); break
            live(app,'app')
            if time.monotonic()>deadline: raise RuntimeError('Gallery did not paint the configured client area')
        if args.encoder_record:
            # Composit encodes its own output at a constant frame rate; the script
            # only paces the scripted actions.
            record=dict(path=str(tmpvideo),fps=args.record_fps)
            if args.record_region:
                record.update(zip(('x','y','width','height'),map(int,args.record_region.split(','))))
            if args.record_quality is not None: record['quality']=args.record_quality
            rpc('startrecord',**record)
            def hold(seconds):
                end=time.monotonic()+seconds
                while (left:=end-time.monotonic())>0:
                    live(app,'app'); time.sleep(min(.1,left))
        else:
            encoder=start(['ffmpeg','-nostdin','-loglevel','error','-f','image2pipe','-vcodec','png','-framerate',str(FPS),
                           '-i','pipe:0','-c:v','libx264','-threads','3','-preset','fast','-crf','16',
                           '-pix_fmt','yuv420p','-movflags','+faststart',str(tmpvideo)],'encoder',env,stdin=sp.PIPE)
            def hold(seconds):
                for _ in range(round(seconds*FPS)):
                    now=time.monotonic(); live(app,'app'); rpc('screenshot',path=str(frame))
                    with frame.open('rb') as f: shutil.copyfileobj(f,encoder.stdin)
                    time.sleep(max(0,now+1/FPS-time.monotonic()))
        def click(dx,dy):
            pos=dict(x=x+dx,y=y+dy); rpc('movemouse',**pos); rpc('mousedown',**pos); rpc('mouseup',**pos)
        if args.office:
            def launch_sheet():
                dll=ROOT.parent/'rbt-office/spreadsheet-wisp/bin/Debug/net10.0/Rbt.SpreadsheetWisp.dll'
                return start(['xvfb-run','-a',dotnet,str(dll),str(workbook)],'sheet',dict(env,WAYLAND_DISPLAY=wl.name))
            tour_office(rpc,hold,launch_sheet,live,document,workbook,(x+25,y+8))
        elif args.desktop:
            from desktop_tour import record
            def launch(dll, argument, name):
                return start([dotnet,str(dll),str(argument)],name,dict(env,WAYLAND_DISPLAY=wl.name))
            record(ROOT.parent, work, args.desktop, rpc, hold, launch, live, win['id'])
        elif args.terminal:
            tour(rpc,hold,work,win['id'])
        else:
            hold(2); click(80,202); hold(1.5); click(221,80); hold(1.5); click(185,190); hold(2)
            # Dismiss outside the menu and switch to the keyed document review tree.
            click(420,405); hold(.5); click(810,80); hold(1.5); click(119,221); click(78,560); hold(2)
        # Drag wm2's own title tab. Check Composit moved the actual toplevel.
        if not args.desktop and not args.office:
            before = next(w for w in rpc('windows') if w['id']==win['id'])
            tab=dict(x=x-15,y=y+50)
            rpc('movemouse',**tab); rpc('mousedown',**tab)
            for i in range(1,9):
                rpc('movemouse',x=tab['x']+i*5,y=tab['y']+i*3); hold(.1)
            rpc('mouseup',x=tab['x']+40,y=tab['y']+24); hold(1.)
            after = next(w for w in rpc('windows') if w['id']==win['id'])
            if (before['x'],before['y'])==(after['x'],after['y']): raise RuntimeError('wm2 tab drag did not move client')
            print('After wm2 drag:',after,flush=True)
        if args.encoder_record:
            sock.settimeout(120)  # stoprecord answers once the MP4 is finalized
            print('Recorded:',rpc('stoprecord'),flush=True)
        else:
            encoder.stdin.close(); encoder.wait(15)
            if encoder.returncode: raise RuntimeError((work/'encoder.log').read_text())
        if args.terminal:
            quit_shell(rpc)
            if app.wait(5) != 7: raise RuntimeError('Terminal did not propagate shell exit status 7')
        if 'EXCEPTION:' in (work/'app.log').read_text(): raise RuntimeError((work/'app.log').read_text()[-4000:])
        shutil.copyfile(tmpvideo,output); print(output)

if __name__=='__main__': main()
