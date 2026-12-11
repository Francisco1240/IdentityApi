using Application.Persons;
using Application.Persons.Commands.CreatePerson;
using Application.Persons.Queries.GetPersonById;
using Domain.Shared;
using Application.Persons.Commands.DeletePerson;
using Application.Persons.Commands.UpdatePerson;
using WebApi.Contracts.Persons;
using Mediator;
using Microsoft.AspNetCore.Mvc;
using WebApi.Abstractions;

namespace WebApi.Controllers
{
    [ApiController]
    [Route("api/persons")]
    public class PersonController : ApiController
    {
        public PersonController(ISender sender) : base(sender) { }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
        {
            Result<PersonResponse> result = await Sender.Send(new GetPersonByIdQuery(id), cancellationToken);

            if (result.IsFailure)
            {
                return HandleFailure(result);
            }

            return Ok(result.Value);
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpdatePersonRequest request, CancellationToken cancellationToken)
        {
            var command = new UpdatePersonCommand(id, request.Name, request.LastName, request.CountryId);
            Result<PersonResponse> result = await Sender.Send(command, cancellationToken);

            if (result.IsFailure)
            {
                return HandleFailure(result);
            }

            return Ok(result.Value);
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            Result result = await Sender.Send(new DeletePersonCommand(id), cancellationToken);

            if (result.IsFailure)
            {
                return HandleFailure(result);
            }

            return NoContent();
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreatePersonCommand command, CancellationToken cancellationToken)
        {
            Result<PersonResponse> result = await Sender.Send(command, cancellationToken);

            if (result.IsFailure)
            {
                return HandleFailure(result);
            }

            return CreatedAtAction(
                nameof(GetById),
                new { id = result.Value.Id },
                result.Value);
        }
    }
}
