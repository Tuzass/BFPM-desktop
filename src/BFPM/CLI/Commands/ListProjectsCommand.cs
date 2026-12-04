using System;
using System.Threading.Tasks;
using Infrastructure.Database;
using Services;

namespace BFPM.CLI.Commands;

public class ListProjectsCommand : ICommand
{
    public ListProjectsCommand()
    {

    }

    public async Task Execute()
    {
        var currentUser = await UserService.GetCurrentUser();

        using (var context = AppDbContextFactory.CreateContext())
        {
            var projects = await DomainService.GetProjectsAssignedToUser(context, currentUser.ID);

            if (projects.Count == 0)
            {
                Console.WriteLine("The current user isn't assigned to any projects");
                return;
            }

            int longestProjectIDLength = 2;
            foreach (var project in projects)
            {
                if (project.ID!.Value.ToString().Length > longestProjectIDLength)
                {
                    longestProjectIDLength = project.ID!.Value.ToString().Length;
                }
            }

            string header = "ID".PadRight(longestProjectIDLength) + " | Project name";
            Console.WriteLine(header);
            foreach (var project in projects)
            {
                Console.WriteLine($"{project.ID!.Value.ToString().PadRight(longestProjectIDLength)} | {project.Name}");
            }
        }
    }
}
