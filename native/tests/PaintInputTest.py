"""Real Paint drag test. Requires two newly opened blank canvases and explicit PIDs.
Only the independently verified desktop agents receive mouse input.
"""
import argparse, concurrent.futures, csv, hashlib, io, json, math, threading, time
from datetime import datetime, timezone
from pathlib import Path
from urllib.request import Request, urlopen
import numpy as np
from PIL import Image

parser=argparse.ArgumentParser()
parser.add_argument('--pid-a',type=int,required=True)
parser.add_argument('--pid-b',type=int,required=True)
parser.add_argument('--out',type=Path,required=True)
args=parser.parse_args();args.out.mkdir(parents=True,exist_ok=True)
ports=(17890,17891);expected={17890:args.pid_a,17891:args.pid_b}
trace=[];roi=(140,200,1190,690);report={'startedUtc':datetime.now(timezone.utc).isoformat(),'allPassed':False,'scope':'two extra WTS sessions; parent input is not measured by this test','roi':roi}

def api(port,path,body=None):
    raw=None if body is None else json.dumps(body).encode()
    request=Request(f'http://127.0.0.1:{port}{path}',data=raw,headers={'Content-Type':'application/json'})
    with urlopen(request,timeout=15) as response: result=json.load(response)
    if not result.get('ok'):raise RuntimeError(result)
    return result.get('data')

def snapshot(port,label):
    with urlopen(f'http://127.0.0.1:{port}/screenshot?engine=auto&format=png&raw=1',timeout=15) as response: raw=response.read()
    (args.out/f'{label}-{port}.png').write_bytes(raw)
    pixels=np.asarray(Image.open(io.BytesIO(raw)).convert('RGB'))
    if pixels.shape[:2]!=(800,1280):raise RuntimeError(f'Unexpected desktop resolution: {pixels.shape}')
    x1,y1,x2,y2=roi;canvas=pixels[y1:y2,x1:x2].copy();r,g,b=canvas[:,:,0],canvas[:,:,1],canvas[:,:,2]
    metrics={'sha256':hashlib.sha256(canvas.tobytes()).hexdigest(),'redPixels':int(np.count_nonzero((r>150)&(g<120)&(b<120))),'bluePixels':int(np.count_nonzero((b>140)&(r<120)&(g<190))),'nonWhitePixels':int(np.count_nonzero(np.any(canvas<245,axis=2)))}
    return metrics

def check_foreground(port):
    windows=api(port,'/windows')
    selected=[w for w in windows if w.get('processId')==expected[port] and w.get('processName','').lower()=='mspaint' and w.get('isForeground')]
    if len(selected)!=1:raise RuntimeError(f'Expected Paint PID {expected[port]} is not foreground on {port}')
    return selected[0]

def path_a(t,concurrent=False):
    radius=20+(200 if concurrent else 160)*t
    angle=(18 if concurrent else 6)*math.pi*t
    return round(630+radius*math.cos(angle)),round(440+0.85*radius*math.sin(angle))

def path_b(t,concurrent=False):
    phase=(t*(25 if concurrent else 6))%1
    triangle=1-abs(2*phase-1)
    return round(220+860*t),round(280+320*triangle)

def drag(port,phase,duration,barrier=None):
    check_foreground(port)
    shape=path_a if port==17890 else path_b
    point=shape(0,phase=='concurrent');api(port,'/mouse/move',{'x':point[0],'y':point[1]})
    if barrier:barrier.wait(timeout=10)
    api(port,'/mouse/click',{'x':point[0],'y':point[1],'button':'left','action':'down'})
    started=time.perf_counter();n=round(duration*20);max_error=0;timestamps=[]
    try:
        for i in range(n+1):
            remaining=started+duration*i/n-time.perf_counter()
            if remaining>0:time.sleep(remaining)
            point=shape(i/n,phase=='concurrent')
            observed=api(port,'/mouse/move',{'x':point[0],'y':point[1]})
            at=time.perf_counter();timestamps.append(at)
            error=max(abs(observed['x']-point[0]),abs(observed['y']-point[1]));max_error=max(max_error,error)
            trace.append({'phase':phase,'port':port,'at':at,'x':point[0],'y':point[1],'observedX':observed['x'],'observedY':observed['y']})
            if i%60==0:check_foreground(port)
    finally:
        api(port,'/mouse/click',{'button':'left','action':'up'})
        ended=time.perf_counter()
        api(port,'/mouse/move',{'x':1130,'y':165})
    return {'port':port,'phase':phase,'started':started,'ended':ended,'elapsedSeconds':ended-started,'mouseMoves':len(timestamps),'maxCoordinateError':max_error,'maxMoveIntervalSeconds':max([b-a for a,b in zip(timestamps,timestamps[1:])] or [0])}

try:
    identities={p:api(p,'/status') for p in ports}
    if len({s['childSessionId'] for s in identities.values()})!=2:raise RuntimeError('Distinct sessions required')
    for p,s in identities.items():
        if not(s['agentOnline'] and s['sameAccountDifferentSessions'] and s['hostSessionId']!=s['childSessionId']):raise RuntimeError('Session identity not ready')
        if s['hostUserSid']!=s['agent']['userSid']:raise RuntimeError('Account identity mismatch')
    if len({s['hostUserSid'] for s in identities.values()})!=1:raise RuntimeError('Different accounts')
    report['identities']=identities;report['paintWindows']={p:check_foreground(p) for p in ports}
    for p,color_x in ((17890,859),(17891,979)):
        api(p,'/mouse/click',{'x':color_x,'y':92,'button':'left','action':'click'})
        api(p,'/mouse/move',{'x':1130,'y':165})
    baseline={p:snapshot(p,'baseline') for p in ports}
    if any(s['nonWhitePixels']>5 for s in baseline.values()):raise RuntimeError('Fresh blank canvases required; no existing artwork will be overwritten')
    print('PHASE_A_ONLY: continuous red drag for 8 seconds',flush=True)
    a=drag(17890,'solo',8);time.sleep(.2)
    after_a={p:snapshot(p,'after-a-only') for p in ports}
    b_unchanged=after_a[17891]['sha256']==baseline[17891]['sha256']
    if not b_unchanged:raise RuntimeError('Idle Paint B canvas changed during A-only input')
    print('PHASE_B_ONLY: continuous blue drag for 8 seconds; idle B was unchanged',flush=True)
    b=drag(17891,'solo',8);time.sleep(.2)
    before_both={p:snapshot(p,'before-concurrent') for p in ports}
    a_unchanged=before_both[17890]['sha256']==after_a[17890]['sha256']
    if not a_unchanged:raise RuntimeError('Idle Paint A canvas changed during B-only input')
    print('PHASE_CONCURRENT: both left buttons held, both streams drawing continuously for 30 seconds',flush=True)
    barrier=threading.Barrier(2);intermediate=[]
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        jobs={p:pool.submit(drag,p,'concurrent',30,barrier) for p in ports}
        for index in range(3):
            time.sleep(9)
            intermediate.append({p:snapshot(p,f'concurrent-{index+1}') for p in ports})
        concurrent_results={p:f.result() for p,f in jobs.items()}
    time.sleep(.25);final={p:snapshot(p,'final') for p in ports}
    overlap=max(0,min(x['ended'] for x in concurrent_results.values())-max(x['started'] for x in concurrent_results.values()))
    checks={'idleBUnchangedDuringAOnly':b_unchanged,'idleAUnchangedDuringBOnly':a_unchanged,'redPresentOnlyOnA':final[17890]['redPixels']>1000 and final[17891]['redPixels']==0,'bluePresentOnlyOnB':final[17891]['bluePixels']>1000 and final[17890]['bluePixels']==0,'bothChangedDuringConcurrent':all(final[p]['sha256']!=before_both[p]['sha256'] for p in ports),'bothFramesProgressed':all(len({frame[p]['sha256'] for frame in intermediate})==3 for p in ports),'overlapAtLeast29Seconds':overlap>=29,'cursorTrackingCorrect':all(x['maxCoordinateError']<=2 for x in (a,b,*concurrent_results.values()))}
    report.update(allPassed=all(checks.values()),checks=checks,solo=[a,b],concurrent=concurrent_results,simultaneousOverlapSeconds=overlap,baseline=baseline,beforeConcurrent=before_both,intermediate=intermediate,final=final,completedUtc=datetime.now(timezone.utc).isoformat())
except Exception as error:
    report['error']=repr(error)
finally:
    for p in ports:
        try:api(p,'/mouse/click',{'button':'left','action':'up'})
        except Exception:pass
    (args.out/'report.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
    if trace:
        with (args.out/'input-trace.csv').open('w',newline='') as file:
            writer=csv.DictWriter(file,fieldnames=list(trace[0]));writer.writeheader();writer.writerows(sorted(trace,key=lambda x:x['at']))
print(json.dumps({k:v for k,v in report.items() if k not in ('identities','paintWindows','intermediate')},indent=2),flush=True)
raise SystemExit(0 if report['allPassed'] else 1)
