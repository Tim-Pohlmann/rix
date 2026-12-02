namespace Rix.Initialize;

/// <summary>What <c>rix initialize</c> can't do itself: it only writes files, so the secrets, the
/// environment that holds the write token, and the commit are left to the user, along with
/// whatever else the setup needs. <see cref="InitializeRunner"/> logs them once the files are
/// written.</summary>
internal static class NextSteps
{
    internal static string For(IInitializeSetup setup) => setup switch
    {
        StandaloneSetup => """

            Next steps:
              1. Add the read token as a repo secret (Settings -> Secrets and variables -> Actions):
                   RIX_READ_TOKEN   PAT, contents:read  (+ actions:read for the CI-failure workflow)
              2. Create a GitHub App with the Contents and Pull requests permissions
                 (both Read & write), install it on this repo, and add its credentials to an
                 environment named 'rix' (Settings -> Environments), limiting its deployment
                 branches to your default branch
                 ("Selected branches and tags"; "Protected branches only" ignores rulesets):
                   RIX_WRITE_APP_ID            the App's ID
                   RIX_WRITE_APP_PRIVATE_KEY   the App's private key (PEM)
              3. Commit and push the two workflow files.
            """,
        // The tokens span every served repo, and the write app's reach is what bounds the
        // factory, so the scope is spelled out. The read token reads the factory too, for its
        // agent home. The served repos still need a trigger of their own, since a workflow_run
        // cannot cross repos: the onboarding skill writes it, which takes the Workflows permission.
        FactorySetup => """

            Next steps:
              1. Add the read token as a repo secret (Settings -> Secrets and variables -> Actions):
                   RIX_READ_TOKEN   PAT, contents:read + actions:read on this repo and every repo
                                    it serves
              2. Create a GitHub App with the Contents, Pull requests, and Workflows permissions
                 (all Read & write), install it on exactly the repos this factory serves, since it
                 bounds where rix can open PRs, and add its credentials to an environment named
                 'rix' (Settings -> Environments), limiting its deployment branches to your
                 default branch
                 ("Selected branches and tags"; "Protected branches only" ignores rulesets):
                   RIX_WRITE_APP_ID            the App's ID
                   RIX_WRITE_APP_PRIVATE_KEY   the App's private key (PEM)
              3. Commit and push the written files: the two workflows and .rix/agent-home, which
                 rix copies into the agent's home on every run.
              4. Onboard each repo this factory serves: run this repo's "rix (agent)" workflow with
                 repo set to its owner/name and the prompt "Onboard this repo to the factory". The
                 PR it opens adds the workflow that dispatches the repo's CI failures here, and
                 lists the secrets left to set. To do it by hand instead, run this in a checkout of
                 that repo:
                   rix initialize <this repo's owner/name>
            """,
        // The dispatch app is the only credential a served repo holds, and it sits in an
        // environment so a workflow pushed to another branch (rix's own branches included) can't
        // read it. The factory's own write app has to reach the repo too, which nothing on this
        // side can check, so the steps say so.
        FactoryServedSetup served => $"""

            Next steps:
              1. Create a GitHub App with the Contents permission (Read & write), install it on
                 {served.FactoryRepo} only, and add its credentials to an environment named 'rix'
                 (Settings -> Environments), limiting its deployment branches to your default
                 branch
                 ("Selected branches and tags"; "Protected branches only" ignores rulesets):
                   RIX_FACTORY_DISPATCH_APP_ID            the App's ID
                   RIX_FACTORY_DISPATCH_APP_PRIVATE_KEY   the App's private key (PEM)
              2. Make sure the factory's RIX_READ_TOKEN and its write app, the one behind
                 RIX_WRITE_APP_ID and RIX_WRITE_APP_PRIVATE_KEY, include this repo.
              3. Commit and push the workflow file.
            """,
        _ => throw new NotSupportedException($"Unexpected initialize setup type: {setup.GetType()}"),
    };
}
