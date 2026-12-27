# Sourced by the steps that call dotnet: nothing asks, sends or stays behind.
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
# The compiler server of this step alone: by default all of a user's builds share one. In the build image (no PIPE_MARK) a step is alone.
[[ -z ${PIPE_MARK:-} ]] || export SharedCompilationId=pipe-$PIPE_MARK
