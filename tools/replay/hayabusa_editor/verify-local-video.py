from tempfile import TemporaryDirectory
from pathlib import Path
import cv2,numpy as np
import editor
from tkinter import Tk
with TemporaryDirectory() as td:
    name = Path(td)/'自定义 导入视频.avi'
    w = cv2.VideoWriter(str(name),cv2.VideoWriter_fourcc(*'MJPG'),12,(160,100))
    assert w.isOpened()
    for i in range(12):w.write(np.full((100,160,3),i*16,np.uint8))
    w.release()
    root = Tk(); app=editor.Editor(root)
    app.mount({'kind':'video','path':str(name)})
    root.update()
    app.seek(11)
    assert app.source.count==12 and app.index==11 and app.photo and not app.source.events and 916<app.source.ts[11]<917
    app.shutdown()
s=editor.Source({'kind':'native','path':str(editor.NATIVE)})
print('native',s.count, len(s.events), len(s.positions), s.ts[-1], 'unrelated local AVI with Chinese path: OK')
s.close()
