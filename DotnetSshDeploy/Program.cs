namespace DotnetSshDeploy;

internal class Program
{
	private static int Main(string[] args)
	{
		return new Deploy().Execute(args);
	}
}
