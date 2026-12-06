# Sourced by the scripts that build a side of a comparison in a worktree under bench/.ab/: ab.sh,
# bdn-ab.sh, queries-ab.sh and runners.sh.
#
# Their EXIT trap removes the worktree they made, but a run killed outright (SIGKILL, a session closed
# under it) leaves it behind, registered with git and a few hundred megabytes, and nothing says so:
# three such trees stayed six weeks. Each run names the ones it finds before it starts. It never
# removes them, since one may be another session's run still going.

# Prints, on stderr, each worktree under <root>/bench/.ab/ with the day it was last touched.
say_leftover_trees() {
    local root="$1" line path
    while IFS= read -r line; do
        case "$line" in
            "worktree $root/bench/.ab/"*)
                path="${line#worktree }"
                echo "left behind: bench/.ab/${path#"$root/bench/.ab/"}, last touched $(date -r "$path" +%F 2>/dev/null)." \
                     "If no run of yours is using it: git worktree remove --force $path" >&2 ;;
        esac
    done < <(git -C "$root" worktree list --porcelain)
}
