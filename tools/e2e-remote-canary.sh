#!/usr/bin/env bash
# PRD V1.1 M5 远程金丝雀：在测试服务器 WIN-0HCOS5TO4J1 部署 3 个 Archive.Agent（每网站集一个），
# 验证远程 Agent → 本机中心 API 的心跳链路（monitor 显示 3 Agent Online + worker 心跳）。
# 归档执行功能已由本地端到端验证；本脚本聚焦部署链路与心跳观测。
# 依赖：python3 + pysmb、schtasks 可远程（RPC 135）、本机与服务器同网段。
# 用法：bash tools/e2e-remote-canary.sh
set -uo pipefail
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1

SERVER=192.0.2.28          # WIN-0HCOS5TO4J1（IPv4 会漂移，跑前用 arp -a 按 MAC 00-0c-29-7e-8c-b7 确认）
LOCAL_IP=192.0.2.27        # 本机（API 监听 0.0.0.0，远程 Agent 经此连中心）
REMOTE_USER="CONTOSO\\svc-monitoring"
REMOTE_PASS="${ARCHIVE_REMOTE_PASSWORD:?set ARCHIVE_REMOTE_PASSWORD}"
REMOTE_SHARE=deployee          # 远程 C:\deployee
REMOTE_BASE="archive-canary"
API_PORT=5099
DB="SPM_E2E_REMOTE_$(date +%s)"
PID_API=""

log() { echo "[canary] $*"; }
# 清理一切残留（http.server 子进程名可能是 python3.exe，taskkill python.exe 匹配不到）
taskkill //F //IM python3.exe >/dev/null 2>&1 || true
taskkill //F //IM python.exe >/dev/null 2>&1 || true
sleep 1
cleanup() {
  for s in ArchiveCanary-A ArchiveCanary-B ArchiveCanary-C ArchiveCanary-Setup; do
    schtasks /delete /s $SERVER /u "$REMOTE_USER" /p "$REMOTE_PASS" /tn "$s" /f >/dev/null 2>&1 || true
  done
  [ -n "$PID_API" ] && kill "$PID_API" 2>/dev/null || true
  # 杀残留 http.server（进程名可能是 python3.exe 或 python.exe）
  taskkill //F //IM python3.exe >/dev/null 2>&1 || true
  taskkill //F //IM python.exe >/dev/null 2>&1 || true
}
trap cleanup EXIT

# ---------- 1. 本机组装 3 个 Agent 目录（net472 产物 + 各站 config） ----------
WORK="$(mktemp -d)/canary"
mkdir -p "$WORK/agent-a" "$WORK/agent-b" "$WORK/agent-c"
cp -r src/Archive.Agent/bin/Debug/net472/. "$WORK/agent-a"/
cp -r "$WORK/agent-a/." "$WORK/agent-b"/
cp -r "$WORK/agent-a/." "$WORK/agent-c"/
for s in a:A b:B c:C; do
  site=${s%%:*}; key=${s##*:}
  cat > "$WORK/agent-$site/archiveagent.config.json" <<EOF
{
  "AgentId": "REMOTE-AGENT-$key",
  "SiteUrl": "http://sp.local/sites/site$key",
  "CenterBaseUrl": "http://$LOCAL_IP:$API_PORT",
  "Token": "demo-agent-token",
  "Version": "1.1.0-canary",
  "FarmId": "CANARY-FARM-01",
  "PollIntervalSeconds": 5,
  "LeaseSeconds": 300,
  "HeartbeatIntervalSeconds": 3,
  "WorkerLeaseSeconds": 30,
  "WorkerSlots": 2,
  "SharePointRoot": "C:/deployee/$REMOTE_BASE/sp",
  "BufferSize": 1048576,
  "VerifyAfterCommit": true,
  "ProgressIntervalBytes": 1048576,
  "MaxRetries": 2
}
EOF
done
log "3 个 Agent 目录组装完成"

# ---------- 2. 传输：本机 HTTP + 远程 schtasks 下载解压运行（SMB 通道抖动时备用通道） ----------
# 随机端口规避任何残留监听冲突
HTTP_PORT=$(( (RANDOM % 10000) + 15000 ))
log "本机 HTTP 端口：$HTTP_PORT"
# 打包 agents.zip（含 agent-a/b/c；路径需 Windows 形式）
WIN_WORK=$(cygpath -w "$WORK")
powershell -NoProfile -Command "Compress-Archive -Path '$WIN_WORK/agent-a','$WIN_WORK/agent-b','$WIN_WORK/agent-c' -DestinationPath '$WIN_WORK/agents.zip' -Force" 2>&1 | tail -2
[ -f "$WORK/agents.zip" ] || { log "agents.zip 打包失败"; exit 1; }
# 提供 setup 脚本（HTTP 拉取内容；注入端口）
sed "s/192.0.2.27:8000/$LOCAL_IP:$HTTP_PORT/" "$PWD/tools/_canary_setup.ps1" > "$WORK/canary-setup.ps1"
# 本机 HTTP 服务（后台；--directory 必须用正斜杠 Windows 路径，反斜杠会被 bash/MSYS 破坏）
# 本机 HTTP 服务（后台；node 静态服务——Windows 原生，规避 MSYS python http.server 的 10054 连接重置问题）
node "$(cygpath -m "$PWD/tools/_static_server.js")" "$(cygpath -m "$WORK")" $HTTP_PORT >"$WORK/http.log" 2>&1 &
HTTP_PID=$!
# 轮询等待服务就绪（--max-time 放宽避免大文件传输超时被误判失败；失败打印 curl 错误定位）
HTTP_OK=0
for i in $(seq 1 10); do
  CODE=$(curl -s --max-time 15 -o /dev/null -w "%{http_code}" "http://127.0.0.1:${HTTP_PORT}/agents.zip" 2>"$WORK/curl-err.log" || true)
  echo "poll $i: code=$CODE" >> "$WORK/http.log"
  if [ "$CODE" = "200" ]; then HTTP_OK=1; break; fi
  sleep 2
done
[ "$HTTP_OK" = 1 ] && log "本机 HTTP 就绪（$HTTP_PORT，agents.zip 可访问）" || { log "HTTP 服务失败"; tail -6 "$WORK/http.log" 2>/dev/null; cat "$WORK/curl-err.log" 2>/dev/null | tail -3; exit 1; }
# 远程：schtasks 下载 setup 并执行（下载→解压→启动 3 个 Agent）
schtasks /create /s $SERVER /u "$REMOTE_USER" /p "$REMOTE_PASS" /tn "ArchiveCanary-Setup" \
  /tr "powershell -NoProfile -ExecutionPolicy Bypass -Command \"Invoke-WebRequest -Uri http://$LOCAL_IP:$HTTP_PORT/canary-setup.ps1 -OutFile C:\\deployee\\canary-setup.ps1 -TimeoutSec 60; powershell -NoProfile -ExecutionPolicy Bypass -File C:\\deployee\\canary-setup.ps1\"" \
  /sc once /st 00:00 /f >/dev/null 2>&1 || { log "schtasks setup 创建失败"; exit 1; }
schtasks /run /s $SERVER /u "$REMOTE_USER" /p "$REMOTE_PASS" /tn "ArchiveCanary-Setup" >/dev/null 2>&1 || { log "schtasks setup 运行失败"; exit 1; }
log "远程 setup 已触发（下载 agents.zip → 解压 → 启动 3 Agent，自带诊断回传）"
# 等待远程 setup 下载/解压/启动 + 诊断回传（POST diag.txt）
sleep 12
if [ -f "$WORK/diag.txt" ]; then log "远程诊断：$(cat "$WORK/diag.txt")"; else log "远程诊断：无回传（远程无法访问本机 HTTP 或 setup 失败）"; fi
kill $HTTP_PID 2>/dev/null || true

# ---------- 3. 远程 schtasks 运行 3 个 Agent ----------
for s in A B C; do
  schtasks /create /s $SERVER /u "$REMOTE_USER" /p "$REMOTE_PASS" /tn "ArchiveCanary-$s" \
    /tr "C:\\deployee\\$REMOTE_BASE\\agent-$(echo $s | tr 'A-Z' 'a-z')\\Archive.Agent.exe console" \
    /sc once /st 00:00 /f >/dev/null 2>&1 || { log "schtasks 创建失败 ArchiveCanary-$s"; exit 1; }
  schtasks /run /s $SERVER /u "$REMOTE_USER" /p "$REMOTE_PASS" /tn "ArchiveCanary-$s" >/dev/null 2>&1 || { log "schtasks 运行失败 ArchiveCanary-$s"; exit 1; }
  log "远程已启动 ArchiveCanary-$s（REMOTE-AGENT-$s）"
done

# ---------- 4. 本机 API（0.0.0.0 监听，供远程 Agent 连接） ----------
SVR=$(grep -o '"server"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
USR=$(grep -o '"user"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
PWD=$(grep -o '"password"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
export Monitoring__ConnectionString="Server=$SVR;Database=$DB;User Id=$USR;Password=$PWD;Encrypt=True;TrustServerCertificate=True"
export Monitoring__Provider="sqlserver"
export Monitoring__AutoMigrate="true"
export Monitoring__MigrationBaseline="01"
export Monitoring__SeedDemo="false"
export Monitoring__FarmId="CANARY-FARM-01"
export Archive__SharePointRoot="C:/temp/canary-sp"
export Archive__StorageRoot="C:/temp/canary-store"
export ASPNETCORE_URLS="http://0.0.0.0:${API_PORT}"
export ASPNETCORE_ENVIRONMENT="Development"
dotnet src/Monitoring.Api/bin/Debug/net8.0/Monitoring.Api.dll >"$WORK/api.log" 2>&1 &
PID_API=$!
for i in $(seq 1 60); do
  if curl -sf --max-time 5 "http://127.0.0.1:${API_PORT}/api/archive/policies" >/dev/null 2>&1; then break; fi
  sleep 1
  [ "$i" = 60 ] && { log "API 启动超时"; tail -30 "$WORK/api.log"; exit 1; }
done
log "本机 API 就绪（0.0.0.0:$API_PORT）"

# ---------- 5. 等待远程心跳并验证 ----------
sleep 45
curl -sf --max-time 5 "http://127.0.0.1:${API_PORT}/api/archive/agents/monitor" > "$WORK/monitor.json" || { log "monitor 拉取失败"; tail -20 "$WORK/api.log"; exit 1; }
python3 - "$(cygpath -m "$WORK/monitor.json")" <<'PY'
import json, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
agents = [a for a in m.get("agents", []) if (a.get("agentId") or "").startswith("REMOTE-AGENT-")]
print(f"[canary] remote agents={len(agents)}")
ok = True
for a in agents:
    ws = a.get("workers", [])
    print(f"[canary] {a.get('agentId')} site={a.get('siteUrl')} status={a.get('status')} workers={[(w.get('slot'), w.get('status')) for w in ws]}")
    if a.get("status") != "Online": ok = False
    if not ws: ok = False
print("RESULT:", "PASS" if ok and len(agents) >= 3 else "FAIL")
sys.exit(0 if ok and len(agents) >= 3 else 1)
PY
