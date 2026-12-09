using System;
using System.Collections.Generic;
using UnityEngine;
using Random = System.Random;

/// <summary>Independent robot lights with random starting phases and a new duty cycle each blink.</summary>
[Serializable]
internal sealed class RandomLightSync : SwarmLightSync
{
    private const float MinDutyCycle = 0.05f;
    private const float MaxDutyCycle = 0.95f;
    private Random random;

    internal void ResetForSwarm(int seed) => random = new Random(seed ^ 0x3B65DA29);

    internal void InitializeRobot(Robot robot)
    {
        robot.randomLightClock = (float)random.NextDouble();
        robot.randomLightDutyCycle = SampleDutyCycle();
    }

    internal override void Step(IReadOnlyList<Robot> robots, SwarmManager swarm, float period, float deltaTime)
    {
        float advance = deltaTime / Mathf.Max(period, 0.05f);
        foreach (Robot robot in robots)
        {
            if (!robot.active) continue;

            float clock = robot.randomLightClock + advance;
            if (clock >= 1f)
            {
                clock = Mathf.Repeat(clock, 1f);
                robot.randomLightDutyCycle = SampleDutyCycle();
            }
            robot.randomLightClock = clock;
        }
    }

    internal override float ReadClock(Robot robot) => robot.randomLightClock;

    internal override void DriveLight(Robot robot, float dutyCycle) => base.DriveLight(robot, robot.randomLightDutyCycle);

    internal override string NeighboursLabel => "Coupled neighbours";

    internal override float MeanNeighbours(IReadOnlyList<Robot> robots, SwarmManager swarm, int activeCount) => 0f;

    internal override void DrawControls(SwarmLightSyncController panel, SwarmManager swarm)
    {
        panel.DrawPeriodControl();
        panel.Row("Light on", $"Random ({MinDutyCycle:P0}–{MaxDutyCycle:P0})");
    }

    private float SampleDutyCycle() => Mathf.Lerp(MinDutyCycle, MaxDutyCycle, (float)random.NextDouble());
}
