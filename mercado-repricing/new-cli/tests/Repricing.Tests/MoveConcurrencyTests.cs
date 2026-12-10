using Repricing.Jobs;
using Repricing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
namespace Repricing.Tests;
public class MoveConcurrencyTests
{
 [Fact] public void MoveAndSubsidyCanRunTogetherButMovesRemainSerialized(){var path=Path.Combine(Path.GetTempPath(),"move-concurrency-"+Guid.NewGuid());Directory.CreateDirectory(path);var runner=new JobRunner(new JobStore(path),null!,null!,null!,null!,NullLogger<JobRunner>.Instance);Assert.True(runner.TryBeginSubsidies());Assert.True(runner.TryBeginMove());Assert.False(runner.TryBeginMove());Assert.True(runner.SubsidyRunning);Assert.True(runner.MoveRunning);runner.EndMove();Assert.True(runner.SubsidyRunning);runner.EndSubsidies();Assert.False(runner.MoveRunning);}
 [Fact] public void StartingMoveDoesNotBlockSubsidy(){var path=Path.Combine(Path.GetTempPath(),"move-concurrency-"+Guid.NewGuid());var runner=new JobRunner(new JobStore(path),null!,null!,null!,null!,NullLogger<JobRunner>.Instance);Assert.True(runner.TryBeginMove());Assert.True(runner.TryBeginSubsidies());runner.EndSubsidies();Assert.True(runner.MoveRunning);runner.EndMove();}
}
