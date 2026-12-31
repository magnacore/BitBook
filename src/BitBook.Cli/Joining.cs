// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;

namespace BitBook.Cli;

/// <summary>
/// The new device's side of a pairing (SPEC §3.5): shows the pairing code, waits for the existing device, has the user
/// compare the 6-digit codes, and waits for the account. <c>init --join</c> and <c>box add</c> share it.
/// </summary>
internal static class Joining
{
    private static readonly TimeSpan PairingWait = TimeSpan.FromMinutes(10);

    /// <summary>Pairs; returns the daemon's state afterwards, or <see langword="null"/> when it didn't happen (the reason is printed).</summary>
    /// <param name="s">The terminal.</param>
    /// <param name="client">The new device's daemon.</param>
    /// <param name="request">The new device.</param>
    /// <param name="scan">Says where to scan the code.</param>
    /// <param name="question">Asks whether the codes match.</param>
    /// <param name="ct">Interrupts it.</param>
    public static async Task<Status?> RunAsync(CliSession s, Daemon.DaemonClient client, StartJoinRequest request, string scan, string question, CancellationToken ct)
    {
        Status status = await client.StartJoinAsync(request, cancellationToken: ct);
        s.Terminal.Out.WriteLine(scan);
        s.Terminal.Out.WriteLine(QrText.Render(status.Pairing.Uri));
        s.Terminal.Out.WriteLine(status.Pairing.Uri);
        DateTime deadline = DateTime.UtcNow + PairingWait;
        while (status.Pairing is not { Code.Length: > 0 } && status.State == DaemonState.Pairing)
        {
            if (DateTime.UtcNow > deadline)
            {
                await client.CancelJoinAsync(new CancelJoinRequest(), cancellationToken: ct);
                s.Terminal.Err.WriteLine("bitbook: no device scanned the code in time.");
                return null;
            }

            await Task.Delay(500, ct);
            status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        }

        if (status.Pairing is null)
        {
            s.Terminal.Err.WriteLine($"bitbook: {(status.Problem.Length > 0 ? status.Problem : "the pairing ended.")}");
            return null;
        }

        s.Terminal.Out.WriteLine($"Account: {status.Pairing.Identity}");
        s.Terminal.Out.WriteLine($"Code: {status.Pairing.Code}");
        bool match = s.Confirm(question);
        status = await client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = match }, cancellationToken: ct);
        if (!match)
        {
            s.Terminal.Err.WriteLine("bitbook: pairing cancelled.");
            return null;
        }

        // Paired, the daemon passes through STARTING on its way to RUNNING.
        while (status.State is DaemonState.Pairing or DaemonState.Starting && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, ct);
            status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        }

        return status;
    }
}
