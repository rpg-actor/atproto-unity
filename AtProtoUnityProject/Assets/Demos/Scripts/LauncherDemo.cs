using System.Text;
using AtProtoUnity;
using UnityEngine;

public class LauncherDemo : MonoBehaviour
{
    public AtProtoLogin Login;
    public AtProtoReader Reader;
    public string ServiceAuthAudience = "did:web:at-games.mhdante.com#atmosphere";

    public string Status { get; private set; } = "Waiting for a session...";
    public AtProtoRecordPage Records { get; private set; }
    public string ServiceAuthToken { get; private set; }

    async Awaitable Start()
    {
        var cancellationToken = destroyCancellationToken;
        while (Login.State != AtProtoLoginState.Authenticated)
            await Awaitable.NextFrameAsync(cancellationToken);

        Status = "Signed in as @" + Login.Session.Handle + " (" + Login.Session.LoginMethod + ")";
        var page = await Reader.FetchRecordsAsync(Reader.CollectionNsid, Reader.Limit, null, cancellationToken);
        if (!page.Succeeded)
        {
            Status += "\nRead failed: " + page.Error.Message;
            return;
        }
        Records = page.Value;

        var token = await Login.AuthenticatedClient.GetServiceAuthAsync(
            ServiceAuthAudience,
            cancellationToken: cancellationToken);
        ServiceAuthToken = token.Succeeded ? token.Value : "failed: " + token.Error.Message;
    }

    void OnGUI()
    {
        var text = new StringBuilder();
        text.AppendLine("Login: " + Login.State + (Login.LastError != null ? " - " + Login.LastError.Message : ""));
        text.AppendLine(Status);
        if (Records != null)
        {
            text.AppendLine(Records.Records.Count + " records in " + Records.CollectionNsid + ":");
            foreach (var record in Records.Records)
                text.AppendLine("  " + record.Uri);
        }
        if (ServiceAuthToken != null)
            text.AppendLine("Service auth: " + ServiceAuthToken);
        GUILayout.Label(text.ToString());

        if (Login.State is AtProtoLoginState.SignedOut or AtProtoLoginState.Failed && GUILayout.Button("Login"))
            Login.Login();
    }
}
