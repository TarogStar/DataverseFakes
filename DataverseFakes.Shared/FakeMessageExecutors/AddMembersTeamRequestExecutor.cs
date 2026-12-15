using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using System;
using System.Linq;

namespace DataverseFakes.FakeMessageExecutors
{
	/// <summary>
	/// Fake message executor for AddMembersTeamRequest
	/// </summary>
	public class AddMembersTeamRequestExecutor : IFakeMessageExecutor
	{
		/// <summary>
		/// Determines whether this executor can execute the given request
		/// </summary>
		/// <param name="request">The organization request</param>
		/// <returns>True if the request is AddMembersTeamRequest</returns>
		public bool CanExecute(OrganizationRequest request)
		{
			return request is AddMembersTeamRequest;
		}

		/// <summary>
		/// Executes the AddMembersTeamRequest
		/// </summary>
		/// <param name="request">The organization request</param>
		/// <param name="ctx">The faked context</param>
		/// <returns>AddMembersTeamResponse</returns>
		public OrganizationResponse Execute(OrganizationRequest request, XrmFakedContext ctx)
		{
			var req = (AddMembersTeamRequest)request;

			if (req.MemberIds == null)
			{
				FakeOrganizationServiceFault.Throw(ErrorCodes.InvalidArgument, "MemberIds parameter is required");
			}

			if (req.TeamId == Guid.Empty)
			{
				FakeOrganizationServiceFault.Throw(ErrorCodes.InvalidArgument, "TeamId parameter is required");
			}

			// Constraint checks (as foreign keys on the membership row): with transactions simulated they wait for a
			// team or user another transaction is creating or deleting, and see only committed records.
			Action checkTeam = () =>
			{
				if (ctx.ConstraintRow("team", req.TeamId) == null)
				{
					FakeOrganizationServiceFault.Throw(ErrorCodes.ObjectDoesNotExist, string.Format("Team with Id {0} wasn't found", req.TeamId.ToString()));
				}
			};
			checkTeam();

			//ToDo:	FakeOrganizationServiceFault.Throw(ErrorCodes.CannotAddMembersToDefaultTeam, "Can't add members to the default business unit team.");

			foreach (var memberId in req.MemberIds)
			{
				var userId = memberId;
				var teammembership = new Entity("teammembership");
				teammembership["teamid"] = req.TeamId;
				teammembership["systemuserid"] = userId;
				// An intersect row: written without Create steps (AddMembersTeam runs no Associate steps either). The team
				// and user are checked in the same step as the write.
				ctx.CreateRecordWithoutPipeline(teammembership, () =>
				{
					checkTeam();
					if (ctx.ConstraintRow("systemuser", userId) == null)
					{
						FakeOrganizationServiceFault.Throw(ErrorCodes.ObjectDoesNotExist, string.Format("SystemUser with Id {0} wasn't found", userId.ToString()));
					}
				});
			}

			return new AddMembersTeamResponse();
		}

		/// <summary>
		/// Gets the type of request this executor is responsible for
		/// </summary>
		/// <returns>The type of AddMembersTeamRequest</returns>
		public Type GetResponsibleRequestType()
		{
			return typeof(AddMembersTeamRequest);
		}
	}
}