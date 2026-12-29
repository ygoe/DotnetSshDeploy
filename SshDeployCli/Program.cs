using DotnetSshDeploy;

namespace SshDeployCli;

public class Program
{
	public static int Main(string[] args)
	{
		return new Deploy().Execute(args);
	}
}
