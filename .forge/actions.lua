return {
    select = function(ctx)
        if string.match(ctx.ref_name, "^refs/tags/v%d+%.%d+%.%d+[%w%.%-]*$") then
            return { "release" }
        end
        return {}
    end,
    release = function(ctx)
        local version = assert(string.match(ctx.ref_name, "^refs/tags/(v%d+%.%d+%.%d+[%w%.%-]*)$"))
        return {
            output = "release",
            base = "set -euo pipefail; bash scripts/build-release.sh " .. version .. " /workspace/build-output",
            packages = {
                read = { { registry = "41021897", ecosystem = "nuget" } },
            },
        }
    end,
}
