//-:cnd:noEmit
using Teck.Cloud.SampleDomain.SampleService.Host;

#if GENERATE_HANDLERS
using JasperFx;

if (args is not ["codegen", "write"])
{
    return 2;
}

var generator = SampleServiceHost.Build([]);
await using (generator.ConfigureAwait(false))
{
    return await generator.RunJasperFxCommands(args).ConfigureAwait(false);
}
#else
await SampleServiceHost.Build(args).RunAsync().ConfigureAwait(false);
#endif
