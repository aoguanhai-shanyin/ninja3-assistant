from __future__ import annotations
import argparse, bisect, csv, json, math, os, subprocess, re, sys, tempfile, time
from pathlib import Path
import tkinter as tk
from tkinter import ttk, filedialog, messagebox
import cv2
import numpy as np
from PIL import Image, ImageTk

HERE=Path(__file__).resolve().parent
REPO=Path(os.environ.get('MUMU_EDITOR_REPO') or HERE.parents[2])
NATIVE=REPO/'tests/fixtures/evidence/2026-11-25/hayabusa-185-native-track-join-01'
RECOGNIZED09=REPO/'tests/fixtures/evidence/2026-11-25/hayabusa-185-sword3-trackoffer-01'
WORKER=REPO/'build/hayabusa-editor/WorkerDryRun/out/Ninja3Worker.exe'
BOARD_09='p1_shuriken_2'
COMMANDS=('Jump','FlipUp','FlipDown','Drop','Roll','Wait','Weapon','Ninjutsu')
LANE={'Jump':'right','FlipUp':'right','FlipDown':'left','Drop':'left','Roll':'left','Weapon':'weapon','Ninjutsu':'skill','Wait':'none'}
def atomic(path, val):
    path=Path(path); tmp=path.with_name('.'+path.name+'.tmp')
    tmp.write_text(json.dumps(val,ensure_ascii=False,indent=2),encoding='utf-8')
    os.replace(tmp,path)

class Source:
    def __init__(self,spec):
        self.spec=spec; self.cap=self.raw=None
        self._next_video_frame=0;self._cached_video_index=None;self._cached_video_frame=None
        self.events=[]; self.positions=[]; self.qpcs=[]; self.recognition=[];self.wide=None;self.rows=None
        if spec['kind'] in ('native','wide09'):
            p=Path(spec['path'])
            if spec['kind']=='native':
                data=json.loads((p/'capture/complete.json').read_text(encoding='utf8'))
                self.width,self.height,ch=map(int,data['sourceSize'])
                if ch!=4:raise ValueError('预期四通道原生源')
                self.rows=[json.loads(l) for l in (p/'capture/frames.jsonl').read_text(encoding='utf8').splitlines()]
                self.freq=int(data['frequency']); self.raw=(p/'capture/native.rgba').open('rb')
                self.label='185 原生回放｜QPC 实测'
            else:
                self.wide=p/'observe'
                data=json.loads((self.wide/'summary.json').read_text(encoding='utf8'))
                self.rows=[x for x in data['wideRetained'] if 920<=x['seq']<=1016]
                self.freq=int(self.rows[0]['frequency']) if self.rows else 0
                self.width=1280; self.height=720
                self.label='#09 已确认实战｜同局 6Hz 观察图 + 精确 Worker 时标'
            if not self.rows or self.freq<=0:raise ValueError('原生索引没有有效画面')
            self.base=self.rows[0]['nativeReturnQpc']
            self.ts=[(r['nativeReturnQpc']-self.base)*1000/self.freq for r in self.rows]
            if any(b<=a for a,b in zip(self.ts,self.ts[1:])):raise ValueError('原生 QPC 不递增')
            self.count=len(self.rows)
            trace=None
            if (p/'worker.jsonl').exists():
                for line in (p/'worker.jsonl').open(encoding='utf8'):
                    e=json.loads(line)
                    if e.get('event')=='hayabusa_first_boss_trace':trace=e['value']
            if trace:
                for row in trace.get('frames',[]):
                    a=row.get('player'); q=row['stamp']['capturedAt']
                    rank=(row.get('guidance') or {}).get('boardRank') or {}
                    if rank.get('gate')=='recognized' and self.base<=q<=self.rows[-1]['nativeReturnQpc']:
                        self.recognition.append(dict(ms=(q-self.base)*1000/self.freq,seq=row['stamp']['sequence'],qpc=q,board=row.get('board'),score=rank.get('firstScore'),margin=rank.get('margin'),reason=(row.get('guidance') or {}).get('reason'),rightUp=row.get('rightUp')))
                    if a and row.get('stage')=='Boss' and self.base<=q<=self.rows[-1]['nativeReturnQpc']:
                        self.positions.append((q,a,row.get('rope'),row['stamp'].get('generation')))
                self.qpcs=[x[0] for x in self.positions]
                for d in trace.get('dispatches',[]):
                    q=d.get('startedQpc') or d.get('sdkAttemptQpc') or d['stamp']['capturedAt']
                    if not self.base<=q<=self.rows[-1]['nativeReturnQpc']:continue
                    up=d.get('sdkUpQpc')
                    self.events.append({'ms':(q-self.base)*1000/self.freq,'move':d.get('move'),'receipt':d.get('receipt'),
                        'qpc':q,'frame':d['stamp']['sequence'],'hold':(up-q)*1000/self.freq if up and d.get('startedQpc') else None,
                        'clock':'SDK Down' if d.get('startedQpc') else 'SDK 尝试/识别'})
                self.events.sort(key=lambda a:a['ms'])
        else:
            path=Path(spec['path'])
            self.cap=cv2.VideoCapture(str(path))
            if not self.cap.isOpened():raise ValueError('无法解码此视频：'+str(path))
            self.fps=float(self.cap.get(cv2.CAP_PROP_FPS))
            self.count=int(self.cap.get(cv2.CAP_PROP_FRAME_COUNT))
            if not (0<self.fps<=240 and self.count>0):raise ValueError('缺少可寻址帧数或帧率')
            self.width=int(self.cap.get(cv2.CAP_PROP_FRAME_WIDTH)); self.height=int(self.cap.get(cv2.CAP_PROP_FRAME_HEIGHT))
            self.ts=[i*1000/self.fps for i in range(self.count)]
            self.label=path.name+'｜按标称帧率'
            if spec.get('timestamps_path'):
                try:
                    with Path(spec['timestamps_path']).open(encoding='utf-8-sig',newline='') as stream:
                        stamps=[float(row['monotonicSeconds']) for row in csv.DictReader(stream)]
                    if len(stamps)!=self.count or any(not math.isfinite(q) for q in stamps) or any(b<=a for a,b in zip(stamps,stamps[1:])):
                        raise ValueError('录像时标数量与画面不匹配，或时标没有严格递增。')
                    self.ts=[(q-stamps[0])*1000 for q in stamps]
                    self.label=path.name+'｜实际采集时标'
                except (OSError,ValueError,KeyError):
                    self.cap.release()
                    raise
    def frame(self,index):
        if self.wide:
            with Image.open(self.wide/self.rows[index]['path']) as im:return im.convert('RGB')
        if self.raw:
            self.raw.seek(self.rows[index]['offset'])
            a=self.raw.read(self.width*self.height*4)
            if len(a)!=self.width*self.height*4:raise ValueError('原生帧截断')
            return Image.fromarray(np.frombuffer(a,np.uint8).reshape(self.height,self.width,4),'RGBA').convert('RGB')
        if type(index) is not int or not 0<=index<self.count:raise ValueError('帧号超出录像范围')
        if index==self._cached_video_index:return self._cached_video_frame.copy()
        try:
            if index!=self._next_video_frame:
                self._next_video_frame=None
                if not self.cap.set(cv2.CAP_PROP_POS_FRAMES,index):raise ValueError('无法定位帧 '+str(index))
            ok,img=self.cap.read()
            if not ok:raise ValueError('无法解码帧 '+str(index))
            image=Image.fromarray(cv2.cvtColor(img,cv2.COLOR_BGR2RGB))
        except Exception:
            self._next_video_frame=self._cached_video_index=self._cached_video_frame=None
            raise
        self._next_video_frame=index+1;self._cached_video_index=index;self._cached_video_frame=image
        return image.copy()
    def near(self,index,tolerance=80):
        if not self.qpcs:return None
        q=self.rows[index]['nativeReturnQpc']; i=bisect.bisect_left(self.qpcs,q)
        candidates=self.positions[max(0,i-1):i+1]
        y=min(candidates,key=lambda x:abs(x[0]-q))
        return y if abs(y[0]-q)*1000/self.freq<=tolerance else None
    def close(self):
        if self.cap:self.cap.release()
        if self.raw:self.raw.close()
        self._next_video_frame=self._cached_video_index=self._cached_video_frame=None

def validate(doc, max_frame, duration_ms, export=False):
    errors=[]
    anchor=doc.get('anchor')
    if not anchor:errors.append('先标记识别锚点。')
    elif type(anchor.get('frame')) is not int or not 0<=anchor['frame']<max_frame or type(anchor.get('ms')) not in (float,int) or not math.isfinite(anchor['ms']) or not 0<=anchor['ms']<=duration_ms:
        errors.append('锚点超出所选素材。')
    steps=doc.get('steps',[])
    if not steps:errors.append('至少添加一条建议指令。')
    picked=[s for s in steps if not export or s.get('confirmed') is True]
    if export and not picked:errors.append('没有明确确认的指令。')
    lane={}
    valid=[]
    for i,s in enumerate(picked,1):
        act=s.get('action'); d=s.get('delayMs'); h=s.get('holdMs')
        if act not in LANE or type(d) is not int or type(h) is not int or not 0<=d<=60000 or not 1<=h<=2000:
            errors.append(f'指令 {i} 无效：延迟 0–60000ms，时长 1–2000ms。'); continue
        if anchor and type(anchor.get('ms')) in (int,float) and anchor['ms']+d+h>duration_ms+1:
            errors.append(f'指令 {i} 超出回放素材；不能验证。')
        valid.append((d,h,act,i))
    for d,h,act,i in sorted(valid):
        k=LANE[act]
        if k=='none':continue
        if lane.get(k,-1)>d:errors.append(f'指令 {i} 与同一控制区 {k} 重叠。')
        lane[k]=max(lane.get(k,0),d+h)
    return errors,picked

class Editor:
    def __init__(self,root):
        self.root=root; self.source=None; self.index=0; self.playing=False; self.photo=None
        self.doc={'schema':'hayabusa-185-editor-session-v1','anchor':None,'trajectory':[],'steps':[]}
        self.session=None; self.pending_role=False; self.slider_lock=False; self.video_bounds=None
        self.cached_frame=None; self.cache_index=-1; self.play_token=0
        root.title('隼白 185 · 离线录制与指令编辑器'); root.geometry('1420x860'); root.minsize(1020,690)
        self.bg='#111a25'; self.top='#172433'; self.ink='#dce8f0'; self.accent='#69e1be'
        root.configure(bg=self.bg)
        style=ttk.Style(); style.theme_use('clam')
        style.configure('.',background=self.bg,foreground=self.ink,fieldbackground=self.top,bordercolor='#2e4050',font=('Microsoft YaHei UI',10))
        style.configure('TButton',background='#24374a',padding=(9,4))
        style.configure('Treeview',background=self.top,fieldbackground=self.top,foreground=self.ink,rowheight=25)
        style.configure('Treeview.Heading',background='#26374a',foreground=self.ink)
        style.map('Treeview',background=[('selected','#35586c')])
        bar=ttk.Frame(root,padding=(12,7));bar.pack(fill='x');self.toolbar=bar
        ttk.Label(bar,text='隼白 185 / 离线编辑器',font=('Microsoft YaHei UI',17,'bold'),foreground=self.accent).pack(side='left',padx=(0,20))
        for label,fn in [('#09 确认实战',self.known09),('实战 185 · 原生回放',self.native),('导入视频…',self.import_video),('打开工程…',self.load),('保存工程…',self.save),('导出确认项…',self.export),('Worker 只读校验…',self.worker_verify)]:
            ttk.Button(bar,text=label,command=fn).pack(side='left',padx=3)
        pane=ttk.Panedwindow(root,orient='horizontal');pane.pack(fill='both',expand=True,padx=12,pady=(0,6))
        first=ttk.Frame(pane,padding=4);side=ttk.Frame(pane,padding=(9,4));pane.add(first,weight=3);pane.add(side,weight=2)
        self.source_info=tk.StringVar(value='选择已录制的实战，或导入自己的实战录像')
        ttk.Label(first,textvariable=self.source_info,foreground=self.accent).pack(anchor='w')
        self.canvas=tk.Canvas(first,bg='#090f18',highlightthickness=0);self.canvas.pack(fill='both',expand=True,pady=6)
        self.canvas.bind('<Configure>',lambda _:self.draw())
        self.canvas.bind('<Button-1>',self.mark_role)
        self.seeker=ttk.Scale(first,from_=0,to=1,command=self.slider);self.seeker.pack(fill='x')
        self.timeline=tk.Canvas(first,bg='#142131',height=33,highlightthickness=0);self.timeline.pack(fill='x')
        self.timeline.bind('<Configure>',lambda _:self.draw_timeline())
        self.timeline.bind('<Button-1>',self.timeline_click)
        nav=ttk.Frame(first);nav.pack(fill='x',pady=5)
        self.play_button=ttk.Button(nav,text='播放',command=self.toggle);self.play_button.pack(side='left')
        for text,dx in [('−10帧',-10),('上一帧',-1),('下一帧',1),('+10帧',10)]:
            ttk.Button(nav,text=text,command=lambda amount=dx:self.step(amount)).pack(side='left',padx=2)
        self.clock_label=tk.StringVar();self.clock_widget=ttk.Label(nav,textvariable=self.clock_label,foreground=self.accent);self.clock_widget.pack(side='left',padx=8)
        marks=ttk.Frame(first);marks.pack(fill='x');self.video_marks=marks
        ttk.Button(marks,text='用当前帧设识别锚点',command=self.anchor).pack(side='left',padx=2)
        ttk.Button(marks,text='点画面标角色位置',command=self.arm_role).pack(side='left',padx=2)
        self.anchor_label=tk.StringVar(value='未设置识别锚点');ttk.Label(marks,textvariable=self.anchor_label).pack(side='left',padx=7)
        label_row=ttk.Frame(first);label_row.pack(fill='x',pady=(4,0));self.video_cue_row=label_row
        ttk.Label(label_row,text='识别线索 / 板名').pack(side='left',padx=3)
        self.cue=tk.StringVar();ttk.Entry(label_row,textvariable=self.cue,width=32).pack(side='left',padx=3)
        ttk.Button(label_row,text='记录到锚点',command=self.update_cue).pack(side='left',padx=3)
        tabs=ttk.Notebook(side);tabs.pack(fill='both',expand=True);self.tabs=tabs
        draft=ttk.Frame(tabs,padding=8);observed=ttk.Frame(tabs,padding=8);track=ttk.Frame(tabs,padding=8)
        tabs.add(draft,text='可编辑指令');tabs.add(observed,text='实战历史（只读）');tabs.add(track,text='角色轨迹')
        ttk.Label(draft,text='相对识别锚点：这些指令是建议，从未自动执行。',wraplength=450).pack(anchor='w',pady=4)
        ttk.Button(draft,text='从 #09 实战回执生成上翻草案',command=self.seed09).pack(anchor='w',pady=3)
        self.steps=self.tree(draft,('延迟 ms','指令','时长 ms','确认'),(80,87,78,70),9)
        self.steps.bind('<<TreeviewSelect>>',self.pick_step)
        frm=ttk.Frame(draft);frm.pack(fill='x',pady=7)
        self.delay=tk.StringVar(value='0');self.hold=tk.StringVar(value='25');self.action=tk.StringVar(value='Jump')
        for i,(label,var) in enumerate([('延迟 ms',self.delay),('时长 ms',self.hold),('动作',self.action)]):
            ttk.Label(frm,text=label).grid(row=0,column=i,sticky='w',padx=3)
            box=ttk.Combobox(frm,textvariable=var,values=COMMANDS,state='readonly',width=12) if i==2 else ttk.Entry(frm,textvariable=var,width=10)
            box.grid(row=1,column=i,sticky='w',padx=3)
        line=ttk.Frame(draft);line.pack(fill='x')
        for label,fn in [('新增',self.add_step),('更新所选',self.update_step),('确认 / 撤销',self.confirm_step),('删除',self.delete_step),('校验',self.check)]:
            ttk.Button(line,text=label,command=fn).pack(side='left',padx=1)
        ttk.Label(observed,text='同一轮的真实 SDK 回执；没有回执不代表未尝试。双击定位。',wraplength=450).pack(anchor='w',pady=4)
        self.actual=self.tree(observed,('素材 ms','动作','回执','实测时长 ms'),(92,85,88,104),15)
        self.actual.bind('<Double-1>',self.seek_actual)
        ttk.Label(observed,text='Worker 确认的识别事件（与播放帧是同钟邻近对齐）',wraplength=430).pack(anchor='w',pady=3)
        self.recog=self.tree(observed,('素材 ms','板','分数','差值'),(90,140,75,75),4)
        self.recog.bind('<Double-1>',self.seek_recognition)
        ttk.Label(track,text='蓝框：历史识别（只读）。绿点：手工轨迹，点击画面定位；可更新备注或删除。',wraplength=430).pack(anchor='w',pady=4)
        self.track=self.tree(track,('帧','素材 ms','坐标 %','备注'),(53,83,98,140),10)
        self.track.bind('<Double-1>',self.seek_track)
        self.note=tk.StringVar();ttk.Entry(track,textvariable=self.note,width=35).pack(anchor='w',pady=4)
        tl=ttk.Frame(track);tl.pack(fill='x')
        ttk.Button(tl,text='更新备注',command=self.note_track).pack(side='left')
        ttk.Button(tl,text='删除所选',command=self.delete_track).pack(side='left',padx=4)
        self.status=tk.StringVar(value='离线工具 · 不连接游戏 · 不执行按键')
        ttk.Label(root,textvariable=self.status,anchor='w',padding=(12,7)).pack(fill='x')
        root.bind('<Left>',lambda e:self.key_step(e,-1));root.bind('<Right>',lambda e:self.key_step(e,1))
        root.protocol('WM_DELETE_WINDOW',self.shutdown)
    def tree(self, parent, labels,widths, height):
        tr=ttk.Treeview(parent,columns=labels,show='headings',height=height,selectmode='browse')
        for label,w in zip(labels,widths):tr.heading(label,text=label);tr.column(label,width=w,anchor='center')
        tr.pack(fill='both',expand=True);return tr
    def tell(self,s):self.status.set(s)
    def guard(self,fn):
        try:return fn()
        except (OSError,ValueError,KeyError,cv2.error) as e:messagebox.showerror('无法完成',str(e),parent=self.root);return None
    def import_video(self):
        f=filedialog.askopenfilename(filetypes=[('视频','*.mp4 *.mov *.mkv *.avi *.webm *.m4v'),('全部文件','*.*')])
        if f:self.guard(lambda:self.mount({'kind':'video','path':f}))
    def native(self):self.guard(lambda:self.mount({'kind':'native','path':str(NATIVE)}))
    def known09(self):
        def job():
            self.mount({'kind':'wide09','path':str(RECOGNIZED09),'boardId':BOARD_09})
            if self.source.recognition:
                first=self.source.recognition[0]; self.seek(bisect.bisect_left(self.source.ts,first['ms']))
                self.tell('已定位第一次真实确诊；画面为6Hz快照，识别时间在历史列表。')
        self.guard(job)
    def mount(self,spec,keep=False):
        prepared=Source(spec)
        self.pause()
        if self.source:self.source.close()
        self.source=prepared;self.index=0;self.cache_index=-1;self.pending_role=False
        if not keep:
            self.doc={'schema':'hayabusa-185-editor-session-v1','anchor':None,'trajectory':[],'steps':[]}
            self.session=None
        self.doc['source']=spec
        self.source_info.set((spec.get('label','')+'  '+prepared.label).strip())
        self.seeker.configure(to=max(1,prepared.count-1))
        self.cue.set('');self.render_tables();self.seek(0)
        self.tell(f'已载入 {prepared.count} 帧 · {prepared.ts[-1]/1000:.2f}s · '+('真实 QPC 与历史回执' if prepared.rows else '视频不携带实战输入；本预览静音'))
    def draw(self):
        if not self.source:return
        cw,ch=max(1,self.canvas.winfo_width()),max(1,self.canvas.winfo_height())
        try:
            if self.cache_index!=self.index:self.cached_frame=self.source.frame(self.index); self.cache_index=self.index
            im=self.cached_frame.copy();im.thumbnail((cw,ch),Image.Resampling.LANCZOS)
            x=(cw-im.width)//2;y=(ch-im.height)//2
            self.video_bounds=(x,y,im.width,im.height)
            self.photo=ImageTk.PhotoImage(im)
            self.canvas.delete('all');self.canvas.create_image(x,y,image=self.photo,anchor='nw')
            match=self.source.near(self.index)
            if match:
                q,b,rope,gen=match;sx=im.width/(self.source.width if q is not None else 1280);sy=im.height/(self.source.height if q is not None else 720)
                if q is not None:
                    lo=bisect.bisect_left(self.source.qpcs,q-self.source.freq*.45);hi=bisect.bisect_right(self.source.qpcs,q)
                    dots=[]
                    for qq,pp,rr,gg in self.source.positions[lo:hi]:
                        if gg==gen:dots+=[x+(pp['left']+pp['right'])*sx/2,y+(pp['top']+pp['bottom'])*sy/2]
                    if len(dots)>3:self.canvas.create_line(*dots,fill='#41b8f3',width=2,dash=(3,2))
                self.canvas.create_rectangle(x+b['left']*sx,y+b['top']*sy,x+b['right']*sx,y+b['bottom']*sy,outline='#41b8f3',width=2)
                if rope is not None:self.canvas.create_line(x,y+rope*sy,x+im.width,y+rope*sy,fill='#47a2d0',dash=(4,5))
            for m in self.doc['trajectory']:
                if m['frame']!=self.index:continue
                a=x+m['x']*im.width;b=y+m['y']*im.height
                self.canvas.create_oval(a-6,b-6,a+6,b+6,outline=self.accent,width=2)
                if m.get('note'):self.canvas.create_text(a+8,b-10,text=m['note'],anchor='w',fill=self.accent)
        except (ValueError,OSError,cv2.error) as e:self.pause();self.tell(str(e))
    def seek(self,i):
        if not self.source:return
        self.index=max(0,min(int(i),self.source.count-1));self.slider_lock=True
        self.seeker.set(self.index);self.slider_lock=False
        s=self.source; at=s.ts[self.index]
        tail=f'  /  QPC {s.rows[self.index]["nativeReturnQpc"]}' if s.rows else (f'  /  原片 +{(at+s.spec["sourceStartMs"])/1000:.3f}s' if 'sourceStartMs' in s.spec else '')
        self.clock_label.set(f'{self.index+1}/{s.count}  ·  {at/1000:.3f}s'+tail)
        self.draw();self.draw_timeline()
    def draw_timeline(self):
        if not self.source:return
        cv=self.timeline;cv.delete('all');w=max(24,cv.winfo_width());maxms=max(1,self.source.ts[-1])
        xx=lambda ms:8+(w-16)*max(0,min(1,ms/maxms))
        cv.create_line(8,9,w-8,9,fill='#2e4050');cv.create_line(8,23,w-8,23,fill='#2e4050')
        for ev in self.source.events:
            x=xx(ev['ms']);cv.create_line(x,4,x,14,fill='#41b8f3' if ev['receipt']=='delivered' else '#808e9e',width=2)
        for r in self.source.recognition:
            x=xx(r['ms']);cv.create_rectangle(x-2,4,x+2,14,outline='#eece79')
        a=self.doc.get('anchor')
        if a:
            x=xx(a['ms']);cv.create_polygon(x,15,x-5,31,x+5,31,fill='#eece79')
            for st in self.doc['steps']:
                if type(st.get('delayMs')) is not int:continue
                x=xx(a['ms']+st['delayMs']);cv.create_line(x,18,x,27,fill=self.accent if st.get('confirmed') else '#9186d6',width=3)
        x=xx(self.source.ts[self.index]);cv.create_line(x,1,x,32,fill='#dce8f0')
    def timeline_click(self,e):
        if not self.source:return
        x=max(0,min(1,(e.x-8)/max(1,self.timeline.winfo_width()-16)))
        self.pause();self.seek(bisect.bisect_left(self.source.ts,x*self.source.ts[-1]))
    def slider(self,v):
        if not self.slider_lock:self.pause();self.seek(round(float(v)))
    def key_step(self,e,dx):
        if e.widget.winfo_class() not in ('TEntry','Entry','TCombobox'):self.step(dx)
    def step(self,d):self.pause();self.seek(self.index+d)
    def pause(self):self.playing=False;self.play_token+=1;self.play_button.configure(text='播放')
    def toggle(self):
        if not self.source:return
        if self.playing:self.pause();return
        if self.index==self.source.count-1:self.seek(0)
        self.playing=True;self.play_token+=1;self.play_button.configure(text='暂停');self.deadline=time.monotonic()-self.source.ts[self.index]/1000
        self.tick(self.play_token)
    def tick(self,token):
        if not self.playing or not self.source or token!=self.play_token:return
        pos=(time.monotonic()-self.deadline)*1000
        i=min(self.source.count-1,bisect.bisect_right(self.source.ts,pos)-1)
        if i>self.index:self.seek(i)
        if self.index>=self.source.count-1:self.pause();return
        self.root.after(16,lambda:self.tick(token))
    def anchor(self):
        if not self.source:return self.tell('先选择素材')
        self.doc['anchor']={'frame':self.index,'ms':self.source.ts[self.index],'cue':self.cue.get().strip()}
        for s in self.doc['steps']:s['confirmed']=False
        self.render_tables();self.tell('已设置锚点；旧指令确认已撤销。')
    def update_cue(self):
        a=self.doc.get('anchor')
        if not a:return self.tell('先标记锚点。')
        cue=self.cue.get().strip()
        if cue!=a.get('cue',''):
            a['cue']=cue
            for step in self.doc['steps']:step['confirmed']=False
            self.render_tables();self.tell('识别说明已更新；旧指令确认已撤销。')
    def arm_role(self):self.pause();self.pending_role=True;self.tell('点击画面标记当前帧的角色中心（绿点）')
    def mark_role(self,e):
        if not (self.pending_role and self.source and self.video_bounds):return
        x,y,w,h=self.video_bounds
        if not (x<=e.x<=x+w and y<=e.y<=y+h):return
        self.pending_role=False
        mark={'frame':self.index,'ms':self.source.ts[self.index],'x':(e.x-x)/w,'y':(e.y-y)/h,'note':self.note.get()}
        self.doc['trajectory']=[m for m in self.doc['trajectory'] if m['frame']!=self.index]+[mark]
        self.doc['trajectory'].sort(key=lambda a:a['frame']);self.render_tables();self.draw();self.tell('手工位置已保存；实战轨迹不变。')
    def render_tables(self):
        if not self.source:return
        for tr in (self.steps,self.actual,self.track,self.recog):tr.delete(*tr.get_children())
        anchor=self.doc.get('anchor')
        self.anchor_label.set(f'锚点：第 {anchor["frame"]+1} 帧 / {anchor["ms"]:.1f}ms' if anchor else '未设置识别锚点')
        for i,s in enumerate(self.doc['steps']):self.steps.insert('','end',iid=str(i),values=(s['delayMs'] if s['delayMs'] is not None else '待填',s['action'],s['holdMs'] if s['holdMs'] is not None else '待填','已确认' if s.get('confirmed') else '草案'))
        for i,d in enumerate(self.source.events):
            self.actual.insert('','end',iid=str(i),values=(f'{d["ms"]:.1f}',d['move'],d['receipt'],f'{d["hold"]:.1f}' if d['hold'] is not None else '未知'))
        for i,r in enumerate(self.source.recognition):
            self.recog.insert('','end',iid=str(i),values=(f'{r["ms"]:.1f}',r['board'],f'{r["score"]:.3f}',f'{r["margin"]:.3f}'))
        for i,m in enumerate(self.doc['trajectory']):
            self.track.insert('','end',iid=str(i),values=(m['frame']+1,f'{m["ms"]:.1f}',f'{m["x"]:.0%},{m["y"]:.0%}',m.get('note','')))
        self.draw_timeline()
    def pick_step(self,_=None):
        if self.steps.selection():
            i=int(self.steps.selection()[0]);s=self.doc['steps'][i]
            self.delay.set('' if s['delayMs'] is None else s['delayMs']);self.action.set(s['action']);self.hold.set('' if s['holdMs'] is None else s['holdMs'])
    def seed09(self):
        if (not self.source or self.source.spec.get('kind')!='wide09'
                or not any(r['board']==BOARD_09 for r in self.source.recognition)):
            return self.tell('请先打开 #09 确认实战。')
        if not any(e['move']=='FlipUp' and e['receipt']=='delivered' for e in self.source.events):
            return self.tell('这段实录没有成功上翻回执，不能生成草案。')
        self.doc['boardId']=BOARD_09
        if any(s.get('basis','').startswith('185 实战回执') for s in self.doc['steps']):
            return self.tell('实战上翻草案已在编辑区。')
        self.doc['steps'].append(dict(action='FlipUp',delayMs=None,holdMs=None,confirmed=False,
            basis='185 实战回执：历史上翻成功发送，不代表时机正确或躲避成功'))
        self.render_tables(); self.steps.selection_set(str(len(self.doc['steps'])-1));self.pick_step()
        self.tell('已加入实战上翻草案；先核对站位和回执，再填写延迟、时长。')
    def read_step(self):return {'delayMs':int(self.delay.get()),'holdMs':int(self.hold.get()),'action':self.action.get(),'confirmed':False}
    def add_step(self):
        if self.source:
            try:self.doc['steps'].append(self.read_step());self.render_tables()
            except ValueError:self.tell('延迟和时长必须是整数毫秒。')
    def update_step(self):
        if self.steps.selection():
            try:
                i=int(self.steps.selection()[0]); old=self.doc['steps'][i]; edited=self.read_step()
                if old.get('basis') and old['action']==edited['action']:edited['basis']=old['basis']
                self.doc['steps'][i]=edited;self.render_tables()
            except ValueError:self.tell('延迟和时长必须是整数毫秒。')
    def confirm_step(self):
        if self.steps.selection():
            i=int(self.steps.selection()[0]);s=self.doc['steps'][i]
            if s.get('delayMs') is None or s.get('holdMs') is None:return self.tell('先填写延迟和时长，再点更新所选。')
            s['confirmed']=not s.get('confirmed',False)
            self.render_tables();self.steps.selection_set(str(i))
    def delete_step(self):
        if self.steps.selection():self.doc['steps'].pop(int(self.steps.selection()[0]));self.render_tables()
    def seek_recognition(self,_=None):
        if self.recog.selection():
            d=self.source.recognition[int(self.recog.selection()[0])];self.pause();self.seek(bisect.bisect_left(self.source.ts,d['ms']))
            self.tell(f'{d["board"]} · Worker帧 {d["seq"]} · QPC {d["qpc"]} · {d["reason"]}')
    def seek_actual(self,_=None):
        if self.actual.selection():
            d=self.source.events[int(self.actual.selection()[0])]
            self.pause();self.seek(bisect.bisect_left(self.source.ts,d['ms']))
            self.tell(f'{d["move"]} {d["receipt"]} · {d["clock"]} QPC {d["qpc"]} · Worker 帧{d["frame"]}')
    def seek_track(self,_=None):
        if self.track.selection():
            m=self.doc['trajectory'][int(self.track.selection()[0])];self.note.set(m.get('note',''));self.pause();self.seek(m['frame'])
    def note_track(self):
        if self.track.selection():
            self.doc['trajectory'][int(self.track.selection()[0])]['note']=self.note.get();self.render_tables();self.draw()
    def delete_track(self):
        if self.track.selection():
            self.doc['trajectory'].pop(int(self.track.selection()[0]));self.render_tables();self.draw()
    def check(self,export=False):
        if not self.source:return ['没有素材'],[]
        errors,picked=validate(self.doc,self.source.count,self.source.ts[-1],export)
        self.tell('；'.join(errors) if errors else f'时序通过：{len(picked)} 条。此校验不判断躲避效果或游戏动作可用性。')
        return errors,picked
    def save(self):
        if not self.source:return self.tell('先选择素材')
        f=filedialog.asksaveasfilename(initialdir=HERE,defaultextension='.json',initialfile=Path(self.session).name if self.session else '编辑工程.json')
        if f:
            def save_job():atomic(f,self.doc);self.session=f;self.tell('工程已保存在 '+f)
            self.guard(save_job)
    def load(self):
        f=filedialog.askopenfilename(initialdir=HERE,filetypes=[('编辑工程','*.json')])
        if not f:return
        self.guard(lambda:self.open_session(f))
    def open_session(self,f):
        d=json.loads(Path(f).read_text(encoding='utf-8-sig'))
        if d.get('schema')!='hayabusa-185-editor-session-v1':raise ValueError('不是编辑器工程；导出规则不能按工程打开。')
        if not isinstance(d.get('steps'),list) or not isinstance(d.get('trajectory'),list):
            raise ValueError('工程内容格式不对。')
        self.mount(d['source'])
        a=d.get('anchor')
        if a:
            frame=a.get('frame');relative=a.get('ms')
            if type(frame) is not int or not 0<=frame<self.source.count or type(relative) not in (int,float) or abs(relative-self.source.ts[frame])>.001:
                raise ValueError('来源或时间戳已变化；禁止沿用旧确认。')
        self.doc=d;self.session=f;self.cue.set((a or {}).get('cue',''))
        self.render_tables();self.seek((a or {}).get('frame',0))
    def export_payload(self):
        errors,steps=self.check(True)
        if errors:raise ValueError('；'.join(errors))
        if self.doc.get('boardId')==BOARD_09:
            if len(steps)!=1 or steps[0].get('action')!='FlipUp':raise ValueError('#09只导出一个明确审核的实战草案：上翻。')
            return {'schema':'hayabusa-editor-reviewed-rule-v2','status':'human-reviewed-offline','workerExecutable':False,
                    'boardId':BOARD_09,'requiredStartSide':'below','sourceDurationMs':self.source.ts[-1],
                    'anchor':self.doc['anchor'],'commands':steps,'reference':self.doc['source'],
                    'limits':'离线解析；人工编辑时序；未验证姿态守卫或触控输出'}
        return {'schema':'hayabusa-editor-confirmed-draft-v1','status':'offline-draft','workerCompatible':False,
                    'reference':self.doc['source'],'anchor':self.doc['anchor'],'trajectoryAnnotations':self.doc['trajectory'],
                    'commands':sorted(steps,key=lambda s:s['delayMs']),
                    'limitations':['仅由操作者确认，未验证识别器集成、游戏行为或动作效果','无运行权限，不可直接作为 Worker 配置']}
    def export(self):
        payload=self.guard(self.export_payload)
        if not payload:return
        f=filedialog.asksaveasfilename(initialdir=HERE,defaultextension='.json',initialfile='已确认规则草案.json')
        if f:
            def done():atomic(f,payload);self.tell('已导出离线草案 '+f)
            self.guard(done)
    def verify_worker_path(self,path):
        if not WORKER.exists():raise ValueError('找不到隔离的 WorkerDryRun；禁止回退到正式运行版。')
        try:r=subprocess.run([str(WORKER),'--mode','verify-editor-rule','--rule-file',str(path)],
                    capture_output=True,text=True,encoding='utf8',timeout=12,creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
        except subprocess.TimeoutExpired as e:raise ValueError('隔离 Worker 校验超时') from e
        if r.returncode:raise ValueError('隔离 Worker 拒绝：'+r.stderr.splitlines()[0][:300] if r.stderr else '隔离 Worker 拒绝')
        e=json.loads(r.stdout.splitlines()[-1]);v=e.get('value',{})
        if e.get('event')!='editor_rule' or v.get('touches')!=0 or v.get('mode')!='offline-parse-only':
            raise ValueError('不是安全的离线校验回包。')
        self.tell('隔离 Worker 只读解析通过 · touches=0 · 不装入运行时')
        return e
    def worker_verify(self):
        f=filedialog.askopenfilename(initialdir=HERE,filetypes=[('已确认规则','*.json')])
        if f:self.guard(lambda:self.verify_worker_path(f))
    def shutdown(self):
        self.pause()
        if self.source:self.source.close()
        self.root.destroy()

def ui_test(root,app):
    # Actual entrypoint/widgets, not a parallel data-only implementation.
    app.mount({'kind':'native','path':str(NATIVE)})
    assert app.source.count==360 and app.source.events
    root.update()
    app.seek(17);assert app.index==17 and app.photo
    app.step(1);assert app.index==18
    app.anchor();assert app.doc['anchor']['frame']==18
    x,y,w,h=app.video_bounds
    app.arm_role();app.canvas.event_generate('<Button-1>',x=int(x+w*.38),y=int(y+h*.54));root.update()
    assert len(app.doc['trajectory'])==1
    app.delay.set('100');app.action.set('FlipUp');app.hold.set('25');app.add_step()
    app.delay.set('220');app.action.set('Jump');app.add_step()
    app.steps.selection_set('0');app.confirm_step()
    data=app.export_payload();assert len(data['commands'])==1 and data['workerCompatible'] is False
    dst=Path(tempfile.gettempdir())/'hayabusa-editor-smoke-tested-session.json';atomic(dst,app.doc)
    assert json.loads(dst.read_text(encoding='utf8'))['steps'][0]['confirmed']
    app.open_session(dst);assert app.index==18 and len(app.doc['trajectory'])==1 and len(app.export_payload()['commands'])==1
    app.toggle();root.after(180,root.quit);root.mainloop();app.pause();assert app.index>18
    bad=dict(app.doc,steps=[dict(action='Jump',delayMs=0,holdMs=100,confirmed=True),dict(action='FlipUp',delayMs=40,holdMs=20,confirmed=True)])
    assert any('重叠' in x for x in validate(bad,app.source.count,app.source.ts[-1],True)[0])
    single=dict(app.doc,steps=[dict(action='Jump',delayMs=60000,holdMs=100,confirmed=True)])
    assert any('超出' in x for x in validate(single,app.source.count,app.source.ts[-1],True)[0])
    app.known09(); root.update()
    assert app.source.spec.get('kind')=='wide09' and app.source.recognition and app.source.events and app.photo
    print(json.dumps(dict(ui=True,nativeFrames=360,recorded09Frames=app.source.count,savedSession=str(dst),exportCommands=1),ensure_ascii=False))
    app.shutdown()

def rule_test(root,app):
    app.known09();root.update()
    assert app.source.wide and app.source.positions and app.source.recognition[0]['board']==BOARD_09
    assert any(x['move']=='FlipUp' and x['receipt']=='delivered' for x in app.source.events)
    app.seek(next(i for i,r in enumerate(app.source.rows) if r['seq']==976))
    app.cue.set('自动自检用锚点；非实战建议');app.anchor()
    app.seed09();assert not app.doc['steps'][0]['confirmed'] and app.doc['steps'][0]['delayMs'] is None
    app.confirm_step();assert not app.doc['steps'][0]['confirmed']
    # These numbers verify the transport only, not a demonstrated timing.
    app.delay.set('123');app.hold.set('29');app.update_step()
    app.steps.selection_set('0');app.confirm_step();assert app.doc['steps'][0]['confirmed']
    data=app.export_payload()
    assert data['schema']=='hayabusa-editor-reviewed-rule-v2'
    export_file=Path(tempfile.gettempdir())/'hayabusa-editor-smoke-reviewed-09-NOT-FOR-GAME.json';atomic(export_file,data)
    parsed=app.verify_worker_path(export_file)['value']
    assert parsed['touches']==0 and parsed['commands'][0]['delayMs']==123 and parsed['commands'][0]['holdMs']==29
    from copy import deepcopy
    failures=[]
    for tag,change in [
      ('unconfirmed',lambda d:d['commands'][0].update(confirmed=False)),
      ('wrong-action',lambda d:d['commands'][0].update(action='Jump')),
      ('wrong-board',lambda d:d.update(boardId='p1_shuriken_1')),
      ('wrong-side',lambda d:d.update(requiredStartSide='above')),
      ('claims-executable',lambda d:d.update(workerExecutable=True)),
      ('out-of-window',lambda d:d['commands'][0].update(delayMs=60000)),
      ('extra-command',lambda d:d['commands'].append(d['commands'][0].copy()))
    ]:
        wrong=deepcopy(data);change(wrong);negative=Path(tempfile.gettempdir())/('hayabusa-editor-fixture-deny-'+tag+'.json');atomic(negative,wrong)
        try:
            app.verify_worker_path(negative)
        except ValueError:failures.append(tag)
    assert len(failures)==7
    event=app.source.recognition[0]
    print(json.dumps(dict(
        observed=dict(frames=app.source.count,roleSamples=len(app.source.positions),realSdk=len(app.source.events),recognitions=len(app.source.recognition),first=event),
        worker=parsed,rejected=failures),ensure_ascii=False))
    app.shutdown()

def main():
    ap=argparse.ArgumentParser();ap.add_argument('--smoke-ui',action='store_true');ap.add_argument('--smoke-rule',action='store_true');ap.add_argument('--video')
    args=ap.parse_args(); root=tk.Tk(); editor=Editor(root)
    if args.smoke_ui:return ui_test(root,editor)
    if args.smoke_rule:return rule_test(root,editor)
    if args.video:editor.guard(lambda:editor.mount({'kind':'video','path':str(Path(args.video).resolve())}))
    else:editor.known09()
    root.mainloop()

if __name__=='__main__':main()
