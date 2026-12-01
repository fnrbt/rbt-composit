"""Drive the Tk86 Office hosts via the compositor seat; never modify the sample files."""
import shutil
import time
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from terminal_tour import key, type_text


def prepare(work, dev):
    samples = dev/'rbt-office-demo/public/samples'
    files = [work/'annual-review.docx', work/'budget.xlsx']
    for target in files:
        shutil.copyfile(samples/target.name, target)
    return files


def tour_office(rpc, hold, launch_sheet, live, document, workbook, origin):
    def click(x, y):
        pos = dict(x=origin[0]+x, y=origin[1]+y)
        rpc('movemouse', **pos); hold(.2)
        rpc('mousedown', **pos); rpc('mouseup', **pos)

    def type_slowly(text):
        for ch in text:
            type_text(rpc, ch); hold(.1)

    def save(path):
        before = path.stat().st_mtime_ns
        key(rpc,31,29)  # Ctrl+S
        deadline = time.monotonic()+10
        while path.stat().st_mtime_ns==before:
            if time.monotonic()>deadline: raise RuntimeError(f'{path.name} did not save')
            time.sleep(.05)
        hold(.8)

    hold(2)
    click(18,13); hold(1); key(rpc,1); hold(.3)
    click(405,657); key(rpc,107); hold(.4)  # end of “A record year”
    type_slowly(' - Desk review'); hold(1.2); save(document)
    with ZipFile(document) as pkg:
        xml = ET.fromstring(pkg.read('word/document.xml'))
        if 'Desk review' not in ''.join(t.text or '' for t in xml.findall('.//{*}t')):
            raise RuntimeError('Text typed in Word was not saved in document.xml')
    print('Verified Word edit in saved DOCX', flush=True)
    sheet = launch_sheet()
    deadline = time.monotonic()+25
    while True:
        live(sheet,'sheet')
        window=next((w for w in rpc('windows') if w['title']=='wisp-spreadsheet'),None)
        if window: break
        if time.monotonic()>deadline: raise RuntimeError('Spreadsheet did not map on Wayland')
        time.sleep(.1)
    wid=window['id']; x,y=origin[0]-25,origin[1]-8
    rpc('resizewindow',id=wid,width=1200,height=820); rpc('movewindow',id=wid,x=x,y=y); rpc('focuswindow',id=wid)
    origin=(x+25,y+8); hold(2.5)
    click(230,309); hold(1)  # B5, turbine maintenance in Q1
    type_slowly('2200'); key(rpc,28); hold(1.5)
    click(512,309)  # F5, the recalculated annual total
    hold(1.8); save(workbook); live(sheet,'sheet')
    with ZipFile(workbook) as pkg:
        xml = ET.fromstring(pkg.read('xl/worksheets/sheet1.xml'))
        value = xml.find(".//{*}c[@r='B5']/{*}v")
        formula = xml.find(".//{*}c[@r='F5']/{*}f")
        total = xml.find(".//{*}c[@r='F5']/{*}v")
        if value is None or float(value.text)!=2200 or formula is None or formula.text.lstrip('=')!='SUM(B5:E5)' or total is None or float(total.text)!=7875:
            raise RuntimeError('Saved XLSX did not retain the edited input, formula and recalculated total')
    print('Verified B5=2200 and F5=SUM(B5:E5)=7875 in saved XLSX', flush=True)
    hold(1.5)
