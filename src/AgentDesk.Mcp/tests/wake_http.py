"""Exercise task wake using real MCP processes, real Kestrel + Pool and six synthetic Windows workstations."""
import argparse
import json
from pathlib import Path
import queue
import subprocess
import threading
import time
import urllib.request
from urllib.parse import urlsplit

from smoke import Client


def run(mcp, harness):
    host = subprocess.Popen(["dotnet",str(harness)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE)
    clients = []
    try:
        lines = queue.Queue()
        threading.Thread(target=lambda: lines.put(host.stdout.readline()),daemon=True).start()
        config = json.loads(lines.get(timeout=15))
        endpoint,credential = config["endpoint"],Path(config["bootstrapFile"])
        address = urlsplit(endpoint)
        assert address.scheme=="http" and address.hostname=="127.0.0.1" and address.port and not address.username
        for number in range(2):
            client = Client(mcp,endpoint,credential,timeout=12)
            clients.append(client)
            info = client.rpc("initialize",dict(protocolVersion="2025-11-25",capabilities={},
                                clientInfo=dict(name=f"Cold harness {number}",version="1")))["result"]
            assert info["serverInfo"]["version"]=="0.6.0"
            client.send("notifications/initialized",notify=True)
        jobs = []
        for i in range(8):
            client = clients[i%2]
            s = client.tool("desk_acquire",dict(requestKey=f"wake-{i+1}",title=f"Inspect assigned window list {i+1}"))
            assert s["autoWakeSupported"] and s["status"]=="queued" and s["seatId"] is None
            jobs.append((client,s["taskId"]))

        def states():
            return [c.tool("desk_task_status",dict(taskId=key)) for c,key in jobs]

        def until(test):
            end = time.monotonic()+15
            while time.monotonic()<end:
                rows=states()
                if test(rows):
                    return rows
                time.sleep(.05)
            raise AssertionError("Timed out waiting for the isolated pool's expected status")

        def invoke(i,name,s,**fields):
            client,key=jobs[i]
            return client.tool(name,dict(taskId=key,leaseGeneration=s["leaseGeneration"],**fields))

        first = until(lambda rows: rows[0]["nextAction"]=="request_windows_unlock" and
                      sum(s["status"]=="running" for s in rows)==5)
        clients[1].tool("desk_retry_startup",dict(taskId=jobs[0][1],leaseGeneration=first[0]["leaseGeneration"],
                                                  requestUnlock=True),error=True)
        invoke(0,"desk_retry_startup",first[0],requestUnlock=True)
        active = until(lambda rows: all(s["status"]=="running" for s in rows[:6]) and
                       all(s["status"]=="queued" for s in rows[6:]))
        assert len({s["seatId"] for s in active[:6]})==6
        # Each task just inspects its own synthetic seat. This is not a native drawing measurement.
        for i,s in enumerate(active[:6]):
            ack=invoke(i,"desk_act",s,action="window_list",args={})
            assert ack["data"]==[]
        assert invoke(7,"desk_cancel",active[7])["status"]=="ended"
        assert invoke(0,"desk_complete",active[0])["status"]=="completed"
        handoff=until(lambda rows:rows[6]["status"]=="running")
        assert handoff[6]["seatId"]==active[0]["seatId"] and handoff[7]["status"]=="ended"
        assert invoke(6,"desk_act",handoff[6],action="window_list",args={})["data"]==[]
        for i in range(1,7):
            assert invoke(i,"desk_complete",handoff[i])["status"]=="completed"
        request=urllib.request.Request(endpoint+"/test/evidence",headers={"Authorization":"Bearer "+credential.read_text(encoding="ascii").strip()})
        with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(request,timeout=4) as response:
            evidence=json.load(response)
        assert (evidence["acquires"],len(evidence["launches"]),evidence["unlocks"],evidence["inputs"])==(8,6,1,0)
        assert len({entry["seatId"] for entry in evidence["launches"]})==6
        print("PASS: real MCP stdio -> real Kestrel/Pool; eight queued acquires, six synthetic cold starts, "
              "one authorized native-unlock simulation, six running/two queued, cross-owner denial, "
              "one queued cancellation, exact seat handoff, seven verified completions; zero desktop input")
    finally:
        for c in clients:
            c.close()
        host.stdin.close()
        try: host.wait(timeout=8)
        except subprocess.TimeoutExpired:
            host.kill()
            host.wait(timeout=5)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mcp",type=Path)
    parser.add_argument("harness",type=Path)
    options=parser.parse_args()
    run(options.mcp.resolve(),options.harness.resolve())
