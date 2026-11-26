#!/usr/bin/env bash
# PRD V1.1 本地端到端验证：3 个网站集 × 每进程 2 worker 并行扫描/归档 + 前端观测数据源（monitor）。
# 依赖：tests/.test-secrets.json（测试 SQL Server 凭据）、已编译的 Monitoring.Api（net8.0）与 Archive.Agent（net472）。
# 用法：bash tools/e2e-archive-agent.sh
set -uo pipefail
cd "$(dirname "$0")/.."

API_PORT=5099
API_URL="http://127.0.0.1:${API_PORT}"
WORK="$(mktemp -d)/e2e"
SP_ROOT="$WORK/sp"        # 模拟 SharePoint 内容目录（API 与 3 个 Agent 共用）
STORE="$WORK/store"       # 归档存储根目录
# MSYS → Windows 路径（Windows 进程（API/Agent.exe）不解析 /tmp/...；环境变量会隐式转换但配置文件不会。
# 用 -m 输出正斜杠：JSON 配置里反斜杠必须转义，而 C:/... 正斜杠在 Windows 文件 API 中同样有效）
SP_WIN=$(cygpath -m "$SP_ROOT" 2>/dev/null || echo "$SP_ROOT")
STORE_WIN=$(cygpath -m "$STORE" 2>/dev/null || echo "$STORE")
DB="SPM_E2E_$(date +%s)"
PID_API=""; PIDS_AGENTS=()

log() { echo "[e2e] $*"; }
cleanup() {
  [ -n "$PID_API" ] && kill "$PID_API" 2>/dev/null || true
  for p in "${PIDS_AGENTS[@]}"; do kill "$p" 2>/dev/null || true; done
  # 删除测试库（尽力而为）
  python3 - "$DB" "$SVR" "$USR" "$PWD" <<'PY' 2>/dev/null || true
import sys
try:
    import pyodbc
except Exception:
    sys.exit(0)
db,svr,usr,pwd=sys.argv[1:5]
try:
    conn=pyodbc.connect(f"DRIVER={{ODBC Driver 17 for SQL Server}};SERVER={svr};DATABASE=master;UID={usr};PWD={pwd};Encrypt=no",timeout=5)
    cur=conn.cursor()
    cur.execute(f"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END")
    conn.commit(); conn.close()
except Exception:
    pass
PY
}
trap cleanup EXIT

# ---------- 1. 准备目录与文件 ----------
mkdir -p "$SP_ROOT/sites/siteA/Shared Documents" "$SP_ROOT/sites/siteB/Shared Documents" "$SP_ROOT/sites/siteC/Shared Documents" "$STORE"
for site in siteA siteB siteC; do
  for i in 1 2 3 4; do
    f="$SP_ROOT/sites/$site/Shared Documents/$site-file$i.txt"
    echo "content of $site-$i" > "$f"
    touch -d "60 days ago" "$f"   # 满足 lastModifiedDays=30 且避开最近修改保护（7 天）
  done
done
log "文件就绪：3 个网站集 × 4 个文件（A2：WorkerSlots=4 并发验证）"

# ---------- 2. 读取测试 SQL Server 凭据 ----------
SVR=$(grep -o '"server"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
USR=$(grep -o '"user"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
PWD=$(grep -o '"password"[^,]*' tests/.test-secrets.json | head -1 | sed 's/.*: *"//;s/"//')
log "SQL Server: $SVR 库: $DB"

# ---------- 3. 启动中心 API（AutoMigrate 自动建库 + 应用 sql/01-34） ----------
export Monitoring__ConnectionString="Server=$SVR;Database=$DB;User Id=$USR;Password=$PWD;Encrypt=True;TrustServerCertificate=True"
export Monitoring__Provider="sqlserver"
export Monitoring__AutoMigrate="true"
export Monitoring__MigrationBaseline="01"   # 01 初始化脚本由 EnsureCreated 建表（EF 模型），迁移从 02 起应用
export Monitoring__SeedDemo="false"
export Monitoring__FarmId="E2E-FARM-01"
export Archive__SharePointRoot="$SP_WIN"
export Archive__StorageRoot="$STORE_WIN"
export ASPNETCORE_URLS="http://127.0.0.1:${API_PORT}"
export ASPNETCORE_ENVIRONMENT="Development"
dotnet src/Monitoring.Api/bin/Debug/net8.0/Monitoring.Api.dll >"$WORK/api.log" 2>&1 &
PID_API=$!
log "API 启动（PID $PID_API）→ $API_URL"

for i in $(seq 1 60); do
  if curl -sf --max-time 5 "$API_URL/api/archive/policies" >/dev/null 2>&1; then break; fi
  sleep 1
  [ "$i" = 60 ] && { log "API 启动超时"; tail -40 "$WORK/api.log"; exit 1; }
done
log "API 就绪"

# ---------- 4. 建 3 个免审批策略（每网站集一个）并扫描（流式入队） ----------
for site in siteA siteB siteC; do
  body="{\"name\":\"E2E-$site\",\"scopeSiteUrl\":\"http://sp.local/sites/$site\",\"lastModifiedDays\":30,\"minFileSizeMb\":0,\"requireApproval\":false,\"retentionDays\":2555,\"dispositionAction\":\"None\"}"
  curl -sf -X POST "$API_URL/api/archive/policies" -H 'Content-Type: application/json' -H 'X-User: domain\sp.admin' -H 'X-Role: SystemAdmin' -d "$body" > "$WORK/policy-$site.json" || { log "策略创建失败"; tail -20 "$WORK/api.log"; exit 1; }
  pid=$(python3 -c 'import sys,json;print(json.load(open(sys.argv[1],encoding="utf-8"))["id"])' "$WORK/policy-$site.json")
  curl -sf -X POST "$API_URL/api/archive/policies/$pid/scan" -H 'X-User: domain\sp.admin' -H 'X-Role: SystemAdmin' > "$WORK/scan-$site.json" || { log "扫描失败"; tail -20 "$WORK/api.log"; exit 1; }
  r=$(python3 -c 'import sys,json;d=json.load(open(sys.argv[1],encoding="utf-8"));print("scanned=%s,created=%s,stream=%s"%(d["scanned"],d["created"],d["stream"]))' "$WORK/scan-$site.json")
  log "策略 $site（id=$pid）扫描：$r"
done

# ---------- 5. 启动 3 个 Archive.Agent（每网站集一个进程，WorkerSlots=2） ----------
for site in siteA siteB siteC; do
  dir="$WORK/agent-$site"; mkdir -p "$dir"
  cp -r src/Archive.Agent/bin/Debug/net472/. "$dir"/
  cat > "$dir/archiveagent.config.json" <<EOF
{
  "AgentId": "E2E-AGENT-$site",
  "SiteUrl": "http://sp.local/sites/$site",
  "CenterBaseUrl": "$API_URL",
  "Token": "demo-agent-token",
  "Version": "1.1.0-e2e",
  "FarmId": "E2E-FARM-01",
  "PollIntervalSeconds": 3,
  "LeaseSeconds": 300,
  "HeartbeatIntervalSeconds": 2,
  "WorkerLeaseSeconds": 15,
  "WorkerSlots": 4,
  "SharePointRoot": "$SP_WIN",
  "BufferSize": 1048576,
  "VerifyAfterCommit": true,
  "ProgressIntervalBytes": 1024,
  "MaxRetries": 3
}
EOF
  (cd "$dir" && ./Archive.Agent.exe console >"$WORK/agent-$site.log" 2>&1 & echo $! > "$WORK/agent-$site.pid") &
  PIDS_AGENTS+=($!)
  log "Agent $site 启动（PID $(cat "$WORK/agent-$site.pid")，WorkerSlots=4）"
done

# ---------- 6. 等待并验证 monitor（心跳 + worker + 任务完成 + 扫描状态） ----------
sleep 25
curl -sf "$API_URL/api/archive/agents/monitor" > "$WORK/monitor.json" || { log "monitor 拉取失败"; tail -30 "$WORK/api.log"; exit 1; }
python3 - "$WORK/monitor.json" <<'PY'
import json,sys
m=json.load(open(sys.argv[1],encoding="utf-8"))
agents=m.get("agents",[]); sites=m.get("sites",[]); scans=m.get("scans",[])
print(f"[e2e] agents={len(agents)} sites={len(sites)} scans={len(scans)}")
ok=True
for a in agents:
    ws=a.get("workers",[])
    print(f"[e2e] agent {a.get('agentId')} site={a.get('siteUrl')} status={a.get('status')} workers={[(w.get('slot'),w.get('status'),w.get('successCount'),w.get('failureCount')) for w in ws]}")
    if a.get("status")!="Online": ok=False
    if not ws: ok=False
for s in sites:
    print(f"[e2e] site {s.get('site')} total={s.get('total')} running={s.get('running')} completed={s.get('completed')} failed={s.get('failed')}")
    if s.get("completed",0)<4: ok=False   # A2：每网站集 4 文件全部归档完成（4 槽并发）
for s in scans:
    print(f"[e2e] scan {s.get('siteUrl')} status={s.get('scanStatus')} queued={s.get('itemsQueuedTotal')}")
print("RESULT:", "PASS" if ok else "FAIL")
sys.exit(0 if ok else 1)
PY

echo "[e2e] A4：taskkill 全部 Archive.Agent → 等待 worker 租约（WorkerLeaseSeconds=15）过期 → 心跳中断可见"
taskkill //F //IM Archive.Agent.exe 2>/dev/null || true
sleep 25
curl -sf --max-time 5 "$API_URL/api/archive/agents/monitor" > "$WORK/monitor-a4.json" || { log "monitor 拉取失败"; exit 1; }
python3 - "$WORK/monitor-a4.json" <<'PY'
import json,sys
m=json.load(open(sys.argv[1],encoding="utf-8"))
agents=m.get("agents",[])
if not agents:
    print("A4 FAIL: 无 agent"); sys.exit(1)
allstale=True
for a in agents:
    st=[w.get("status") for w in a.get("workers",[])]
    print(f"[e2e] A4 agent {a.get('agentId')} workers={st}")
    if not st or any(s!="Stale" for s in st): allstale=False
if allstale:
    print("A4 PASS: kill 后全部 worker 租约过期 → 心跳中断可见"); sys.exit(0)
print("A4 FAIL"); sys.exit(1)
PY
echo "[e2e] done"
