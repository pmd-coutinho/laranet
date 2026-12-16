# shellcheck shell=bash
# Sourced by the benchmark backlog scripts: the few things that differ between Linux and macOS.
# - load_avg: the 1, 5 and 15-minute load averages ("/proc/loadavg" on Linux, "sysctl vm.loadavg" on macOS).
# - pin <cpus> <command...>: runs the command under "taskset -c <cpus>" where taskset exists. macOS cannot pin
#   threads to cores, so there it runs the command as is.
# - bench_pinning: "yes" when pinning works on this machine.
# On macOS, RUNNER_CPUS and SERVER_CPUS are recorded as "unpinned" and LARANET_BENCH_SERVER_CPUS is not exported.
load_avg() {
  if [[ -r /proc/loadavg ]]; then cut -d' ' -f1-3 /proc/loadavg
  else sysctl -n vm.loadavg | tr -d '{}' | awk '{ print $1, $2, $3 }'; fi
}
load_at_most() { load_avg | awk -v m="$1" '{ exit !($1 <= m) }'; }
if command -v taskset >/dev/null 2>&1; then bench_pinning=yes; else bench_pinning=no; fi
pin() {
  local cpus=$1; shift
  if [[ $bench_pinning == yes && $cpus != unpinned ]]; then taskset -c "$cpus" "$@"; else "$@"; fi
}
